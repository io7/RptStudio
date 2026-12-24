using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using Microsoft.VisualStudio.PlatformUI;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView : UserControl
{
    private static readonly Dictionary<string, FontFamily> InstalledFonts = Fonts.SystemFontFamilies
        .GroupBy(font => font.Source, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
    private readonly TreeView tree = new();
    private readonly CanvasPaper paper = new() { Background = Brushes.White, Margin = new Thickness(18), MinHeight = 350, Focusable = true };
    private readonly TextBox label = new() { MaxLength = 2048, Padding = new Thickness(6, 3, 6, 3) };
    private readonly TextBlock description = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<TemplateObject, (TreeViewItem Node, Border Frame, TextBlock Text)> visuals = new();
    private TemplateChanges edits = new();
    private readonly ComboBox documents = new() { MinWidth = 125, Margin = new Thickness(4) };
    private readonly Button openSubreport = new() { Content = "Open subreport", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly WrapPanel geometry = new(), gridOptions = new();
    private readonly TextBox[] coordinates = new TextBox[4];
    private readonly CheckBox gridLines = new() { Content = "Grid lines" }, rowTotals = new() { Content = "Row totals" }, columnTotals = new() { Content = "Column totals" };
    private readonly Func<TemplateObject, string, int?, Task<PreviewTable>> previewGrid;
    private readonly Label caption;
    private readonly ComboBox bindings = new() { MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left };
    private TemplateLayout current = new();
    private readonly Expander rowPanel;
    private readonly Button printButton = new() { Content = "Print preview", Margin = new Thickness(3) };
    private readonly Grid designSurface = new();
    private readonly Func<bool> canEdit;
    private readonly Action<bool> dirtyChanged;
    private TemplateObject? selected;
    private bool updating;
    private bool readOnly;

    public bool IsDirty => edits.Count != 0;
    public TemplateChanges Changes() => edits;
    public TemplateLayout RootLayout => ((TemplateSubreport)documents.Items[0]).Layout;
    public (string Scope, string? Control, string? Group) Selection =>
        ((documents.SelectedItem as TemplateSubreport)?.Id ?? "", selected?.Id ?? (selectedGroup == null ? selectedSection?.Id : null), selectedGroup?.Id);

    public TemplateView(Func<bool> canEdit, Action<bool> dirtyChanged, Func<RestoreRevision> captureRevision,
        Func<TemplateObject, string, int?, Task<PreviewTable>> previewGrid,
        Func<string, string, Task<TemplateRow>> previewRow, Func<string, string, Task<string>> checkSuppress,
        Func<string, string, Task<string>> checkFormat, Action<TemplateInsertion> insertControl, Action<TemplateNewGroup> insertGroup, Action<TemplateNewCrossTab> insertCrossTab,
        Action<TemplateGroupSummary> insertSummary, Action<string> deleteControl, Action<TemplateDestination> setDestination,
        Func<TemplateSubreportLinkChange[], int?, bool> setSubreportLinks, Action<TemplatePictureBinding> setPictureBinding,
        Func<TemplateScript, Task<string>> checkScript, Func<TemplateScript, bool> applyScript,
        Func<TemplateFormatTarget, Task<TemplatePropertySheet>> inspectFormat, Func<TemplateObjectFormat, Task<string>> validateObjectFormat,
        Func<TemplateObjectFormat, bool> setObjectFormat, Func<TemplateTextTarget, Task<TemplateTextEditor>> inspectText,
        Func<TemplateTextContent, string?> setTextContent, Func<TemplatePrintDateAndTime, bool> setPrintDateAndTime,
        Func<TemplateParameterChange, string?> setParameter, Func<TemplateNewRunningTotal, string?> insertRunningTotal,
        Func<TemplateRunningTotalChange, string?> setRunningTotal, Func<TemplateGroupOrderChange, string?> setGroupOrder, RenderPreview print, Func<string> reportPath)
    {
        this.previewGrid = previewGrid;
        this.previewRow = previewRow;
        this.checkSuppress = checkSuppress;
        this.checkFormat = checkFormat;
        this.canEdit = canEdit;
        this.captureRevision = captureRevision;
        this.dirtyChanged = dirtyChanged;
        this.insertControl = insertControl;
        this.insertGroup = insertGroup;
        this.insertCrossTab = insertCrossTab;
        this.insertSummary = insertSummary;
        this.deleteControl = deleteControl;
        this.setDestination = setDestination;
        this.setSubreportLinks = setSubreportLinks;
        this.setPictureBinding = setPictureBinding;
        this.inspectFormat = inspectFormat;
        this.validateObjectFormat = validateObjectFormat;
        this.setObjectFormat = setObjectFormat;
        this.inspectText = inspectText;
        this.setTextContent = setTextContent;
        this.setPrintDateAndTime = setPrintDateAndTime;
        this.setParameter = setParameter;
        this.insertRunningTotal = insertRunningTotal;
        this.setRunningTotal = setRunningTotal;
        this.setGroupOrder = setGroupOrder;
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true);
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        TextElement.SetForeground(paper, Brushes.Black);
        AutomationProperties.SetName(paper, "Report canvas");
        AutomationProperties.SetAutomationId(paper, "RptStudioCanvasPaper");

        var grid = designSurface;
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(205), MinWidth = 100 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        var outline = new DockPanel { Margin = new Thickness(6) };
        var title = new TextBlock { Text = "Report outline", FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 4, 0, 8) };
        UseDesignerTextColor(title);
        DockPanel.SetDock(title, Dock.Top);
        outline.Children.Add(title);
        AutomationProperties.SetName(documents, "Report design");
        AutomationProperties.SetAutomationId(documents, "RptStudioDocuments");
        documents.SelectionChanged += (_, _) => { if (!updating && documents.SelectedItem is TemplateSubreport d) Render(d.Layout); };
        DockPanel.SetDock(documents, Dock.Top);
        outline.Children.Add(documents);
        AutomationProperties.SetAutomationId(printButton, "RptStudioPrintPreview");
        printButton.Click += (_, _) =>
        {
            var preview = new PrintPreviewView(print, RootLayout, reportPath(), ClosePrintPreview);
            Content = preview;
            PropertySelectionChanged?.Invoke();
            preview.Open();
        };
        DockPanel.SetDock(printButton, Dock.Bottom);
        outline.Children.Add(printButton);
        AutomationProperties.SetAutomationId(scriptsButton, "RptStudioFormulaWorkshop");
        scriptsButton.Click += (_, _) => _ = OpenWorkshopAsync(checkScript, applyScript);
        DockPanel.SetDock(scriptsButton, Dock.Bottom);
        outline.Children.Add(scriptsButton);
        AutomationProperties.SetAutomationId(toolsToggle, "RptStudioShowReportTools");
        toolsToggle.ToolTip = "Open report-specific tools for groups, drawings and data previews";
        toolsToggle.Checked += (_, _) => reportTools.Visibility = Visibility.Visible;
        toolsToggle.Unchecked += (_, _) => reportTools.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(toolsToggle, Dock.Bottom);
        outline.Children.Add(toolsToggle);
        tree.BorderThickness = new Thickness(0);
        AutomationProperties.SetName(tree, "Report outline");
        tree.SelectedItemChanged += (_, e) =>
        {
            var tag = (e.NewValue as TreeViewItem)?.Tag;
            var grp = tag as TemplateGroup;
            var sort = tag as TemplateRecordSort;
            TemplateSection? sec = tag is int idx && idx >= 0 && idx < current.Sections.Length ? current.Sections[idx]
                : grp != null && grp.HeaderSection >= 0 && grp.HeaderSection < current.Sections.Length ? current.Sections[grp.HeaderSection] : null;
            Select(tag is TemplateTextElement run ? run.Owner : tag as TemplateObject, grp, sec, sort);
        };
        outline.Children.Add(tree);
        grid.Children.Add(outline);
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch };
        splitter.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        Grid.SetColumn(splitter, 1);
        grid.Children.Add(splitter);

        var designer = new DockPanel();
        Grid.SetColumn(designer, 2);
        BuildToolbar();
        DockPanel.SetDock(toolbar, Dock.Top);
        designer.Children.Add(toolbar);
        DockPanel.SetDock(features, Dock.Top);
        designer.Children.Add(features);
        DockPanel.SetDock(placementOptions, Dock.Top);
        designer.Children.Add(placementOptions);
        BuildInsertGroup();
        DockPanel.SetDock(newGroupForm, Dock.Top);
        designer.Children.Add(newGroupForm);
        BuildInsertCrossTab();
        DockPanel.SetDock(newCrossTabForm, Dock.Top);
        designer.Children.Add(newCrossTabForm);
        var inspector = new StackPanel();
        var inspectorArea = new Grid { Margin = new Thickness(12, 6, 12, 12) };
        inspectorArea.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 640 });
        inspectorArea.Children.Add(inspector);
        description.Margin = new Thickness(0, 0, 0, 8);
        UseDesignerTextColor(description);
        AutomationProperties.SetAutomationId(description, "RptStudioSelection");
        inspector.Children.Add(description);
        caption = new Label { Content = "_Label text", Target = label, Padding = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetLabeledBy(label, caption);
        inspector.Children.Add(caption);
        AutomationProperties.SetName(label, "Label text");
        AutomationProperties.SetAutomationId(label, "RptStudioLabelText");
        label.TextChanged += (_, _) => ChangeText();
        // Leaving the sidebar label ends its caption change as one undo step. Its own Cut, Copy and Paste menu does not.
        label.LostKeyboardFocus += (_, e) => { if (!InMenuOf(e.NewFocus as DependencyObject, label)) SealCaptionSession(); };
        inspector.Children.Add(label);
        BuildInspector(inspector);
        reportTools.Content = inspectorArea;
        reportTools.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) =>
        {
            if (!updating) PropertySelectionChanged?.Invoke();
        }));
        reportTools.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => PropertySelectionChanged?.Invoke()));
        reportTools.AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) =>
        {
            if (!updating) PropertySelectionChanged?.Invoke();
        }));
        AutomationProperties.SetName(reportTools, "Report tools");
        AutomationProperties.SetAutomationId(reportTools, "RptStudioReportTools");
        DockPanel.SetDock(reportTools, Dock.Right);
        designer.Children.Add(reportTools);
        rowPanel = BuildRowPreview();
        DockPanel.SetDock(rowPanel, Dock.Top);
        designer.Children.Add(rowPanel);
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = paper
        };
        AutomationProperties.SetName(scroll, "Report layout");
        designer.Children.Add(scroll);
        grid.Children.Add(designer);
        Content = grid;
        WireCanvasInput((ordinal, fromOutline) => _ = OpenWorkshopAsync(checkScript, applyScript, ordinal, fromOutline));
    }

    private static void UseDesignerTextColor(FrameworkElement element) =>
        element.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

    private static Expander DesignerExpander(string mnemonic)
    {
        var header = new AccessText { Text = mnemonic, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 2, 0, 2) };
        UseDesignerTextColor(header);
        var expander = new Expander { Header = header, Padding = new Thickness(4, 2, 4, 2) };
        UseDesignerTextColor(expander);
        AutomationProperties.SetName(expander, mnemonic.Replace("_", ""));
        return expander;
    }

    private void ClosePrintPreview()
    {
        if (Content is not PrintPreviewView preview) return;
        preview.Close();
        Content = designSurface;
        PropertySelectionChanged?.Invoke();
        printButton.Focus();
    }

    public void ShowLayout(TemplateLayout layout, bool isReadOnly, bool preserveSelection = false, string? insertedName = null,
        (string Scope, string? Control, string? Group)? selection = null, TemplateChanges? pending = null)
    {
        var previous = selection ?? (preserveSelection ? Selection : default);
        int? savedPlacement = preserveSelection && selection == null && insertedName == null ? selected?.FormatIndex : null;
        var previousElement = preserveSelection && insertedName == null && previous.Scope == Selection.Scope ? SelectedTextElement : null;
        string? previousGroup = insertedName == null ? previous.Group : null;
        // Load and reload start a new history. Save, operations and Undo keep it; an open caption
        // change goes into it before its frames and pending edits are replaced.
        if (!preserveSelection) ClearGroupHistory();
        else SealCaptionSession();
        ClosePrintPreview();
        printButton.IsEnabled = layout.LegacyArchive == null;
        readOnly = isReadOnly;
        updating = true;
        if (!preserveSelection) rowInput.Text = "{}";
        edits = pending?.Copy() ?? new() { Revision = layout.Revision, WriteVersion = layout.WriteVersion };
        documents.Items.Clear();
        foreach (var document in TemplateSubreport.All(layout)) documents.Items.Add(document);
        var active = documents.Items.Cast<TemplateSubreport>().FirstOrDefault(d => d.Id == previous.Scope) ?? (TemplateSubreport)documents.Items[0];
        documents.SelectedItem = active;
        documents.Visibility = documents.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        updating = false;
        // A placement ordinal belongs to the scope it was read in.
        if (active.Id != previous.Scope) savedPlacement = null;
        var objects = active.Layout.Sections.SelectMany(s => s.Objects);
        var keep = insertedName != null ? objects.FirstOrDefault(o => o.Name == insertedName)
            : savedPlacement is int index ? objects.FirstOrDefault(o => o.FormatIndex == index)
            : objects.FirstOrDefault(o => o.Id == previous.Control);
        Render(active.Layout, keep, keepGroup: previousGroup, keepSection: insertedName == null ? previous.Control : null);
        if (previousElement != null && keep != null && previousElement.Owner?.FormatIndex == keep.FormatIndex &&
            visuals[keep].Node.Items.OfType<TreeViewItem>().FirstOrDefault(n => n.Tag is TemplateTextElement e && e.Index == previousElement.Index) is { } child)
        {
            visuals[keep].Node.IsExpanded = true;
            child.IsSelected = true;
        }
        dirtyChanged(IsDirty);
    }

    private TemplateBounds Bounds(TemplateObject obj) => edits.Bounds.TryGetValue(obj.Id, out var b) ? b : obj.Bounds;
    private string TextOf(TemplateObject obj) => edits.Labels.TryGetValue(obj.Id, out var t) ? t :
        edits.Bindings.TryGetValue(obj.Id, out var source) ? "{" + source + "}" : obj.Text;

    private void Render(TemplateLayout layout, TemplateObject? keep = null, TemplateRow? row = null, string? keepGroup = null, string? keepSection = null)
    {
        // Returning to the same scope after a switch must not revive an earlier calculation.
        if (row == null) rowPreviewRevision++;
        // The frames are rebuilt and an object can get a new identity. Close an open caption edit
        // without applying it again; its text is already in the pending edits that ShowLayout kept or replaced.
        EndTextEdit(TextEditEnd.Drop, false);
        // An open sidebar caption change, such as before switching subreports, is one step too.
        SealCaptionSession();
        EndCanvasMove();
        pressedDatabaseField = null;
        showingPreview = row != null;
        selectTool.IsChecked = true;
        newGroupForm.Visibility = Visibility.Collapsed;
        newCrossTabForm.Visibility = Visibility.Collapsed;
        UpdateToolbar(layout);
        ShowExtendedFeatures();
        var fieldChoices = layout.DatabaseFields.Select(source => new TemplateFieldChoice { Source = source })
            .Concat(layout.ReportFields ?? Array.Empty<TemplateFieldChoice>()).ToArray();
        fieldPicker.ItemsSource = fieldChoices;
        fieldPicker.SelectedIndex = fieldChoices.Length > 0 ? 0 : -1;
        fieldTool.ToolTip = fieldChoices.Length > 0 ? "Choose a field and place it in a report section" : "This report has no supported fields";
        if (keep == null && ReferenceEquals(current, layout)) keepGroup ??= selectedGroup?.Id;
        current = layout;
        scriptsButton.IsEnabled = !readOnly && (layout.CanCreateScript || layout.Scripts?.Length > 0);
        selectedGroup = null;
        selected = null;
        visuals.Clear();
        tree.Items.Clear();
        paper.Children.Clear();
        if (row == null) rowMessage.Text = "";
        rowPanel.Visibility = layout.LegacyArchive == null ? Visibility.Visible : Visibility.Collapsed;
        if (layout.LegacyArchive is { } archive)
        {
            paper.Width = 480;
            paper.Children.Add(new TextBlock { Text = "Legacy Crystal report", FontSize = 22, Margin = new Thickness(8) });
            paper.Children.Add(new TextBlock { Text = "This pre-Unicode archive opens for inspection. Saving a copy preserves its original format.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) });
            if (archive.Layout is { Problem: null })
                paper.Children.Add(new TextBlock { Text = "To check whether you can edit a separate copy, choose File → New → RptStudio Editable Copy from Crystal Reports 8.5…",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) });
            foreach (string name in archive.DeclaredControls)
            {
                var declaration = new TreeViewItem { Header = name, Tag = name, ContextMenu = objectMenu };
                AutomationProperties.SetAutomationId(declaration, "RptStudioClass" + name);
                tree.Items.Add(declaration);
            }
            if (archive.Layout is { } legacyLayout) ShowLegacyLayout(legacyLayout);
            if (archive.Fields is { } fields) ShowLegacyFields(fields);
            Select(null);
            description.Text = "The outline lists the control classes declared in this archive.";
            return;
        }
        paper.Width = Math.Min(4800, Math.Max(240, layout.WidthTwips / 15d));
        var bands = new Canvas[layout.Sections.Length];
        var nodes = new TreeViewItem[bands.Length];
        var starts = new double[bands.Length + 1];
        for (int i = 0; i < bands.Length; i++)
        {
            var section = layout.Sections[i];
            bool hidden = row?.Sections[i].Hidden == true;
            nodes[i] = new TreeViewItem { Header = section.Name, IsExpanded = true, Tag = i, ContextMenu = objectMenu };
            if (!string.IsNullOrEmpty(section.Id)) AutomationProperties.SetAutomationId(nodes[i], "RptStudioSection" + section.Id);
            tree.Items.Add(nodes[i]);
            paper.Children.Add(new TextBlock
            {
                Text = section.Name + (section.Suppressed ? " (suppressed)" : ""), Tag = i, ContextMenu = objectMenu,
                Background = Brushes.AliceBlue, Foreground = Brushes.DarkSlateGray,
                Padding = new Thickness(6, 2, 0, 2), FontSize = 11, Visibility = hidden ? Visibility.Collapsed : Visibility.Visible
            });
            double height = section.HeightTwips;
            foreach (var obj in section.Objects)
            {
                var box = Bounds(obj);
                height = Math.Max(height, box.Top + (obj.Stroke?.EndSection > i || obj.Stroke?.EndsAtTop == true ? 0d : box.Height));
            }
            string? bandColor = row?.Sections[i].Background ?? section.BackColor;
            bands[i] = new SectionCanvas(this) { ContextMenu = objectMenu, ClipToBounds = true, Background = ColorBrush(bandColor) ?? Brushes.Transparent, Tag = i,
                Height = Math.Max(14, Math.Min(6000, height / 15d)) };
            AutomationProperties.SetName(bands[i], section.Name);
            AutomationProperties.SetAutomationId(bands[i], "RptStudioBand" + i.ToString(CultureInfo.InvariantCulture));
            if (row?.Sections[i].Background is { Length: > 0 } evalBg) AutomationProperties.SetItemStatus(bands[i], "Background " + evalBg);
            bands[i].PreviewMouseLeftButtonDown += PlaceControl;
            bands[i].Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            starts[i+1] = starts[i] + (hidden ? 0 : bands[i].Height);
            paper.Children.Add(bands[i]);
        }
        TreeViewItem? previousGroupNode = null;
        foreach (var group in layout.Groups ?? Array.Empty<TemplateGroup>())
        {
            TreeViewItem node;
            if (group.HeaderSection >= 0 && group.HeaderSection < nodes.Length && nodes[group.HeaderSection].Tag is int)
            {
                node = nodes[group.HeaderSection];
                node.Header = layout.Sections[group.HeaderSection].Name + " · " + group.Field;
            }
            else
            {
                node = new TreeViewItem { Header = "Group by " + group.Field };
                tree.Items.Add(node);
            }
            node.Tag = group;
            node.ContextMenu = objectMenu;
            AutomationProperties.SetAutomationId(node, "RptStudioGroup" + group.Id);
            if (group.Id == keepGroup) previousGroupNode = node;
        }
        var groups = new Dictionary<string, TreeViewItem>();
        for (int i = 0; i < bands.Length; i++)
        {
            for (int j = 0; j < layout.Sections[i].Objects.Length; j++)
            {
                var obj = layout.Sections[i].Objects[j];
                var owner = obj.GridId != null && groups.TryGetValue(obj.GridId, out var group) ? group : nodes[i];
                AddObject(owner, bands, starts, i, obj, row?.Sections[i].Objects[j]);
                if (obj.CrossTab != null) { groups[obj.Id] = visuals[obj].Node; visuals[obj].Node.IsExpanded = true; }
            }
        }
        AddDatabaseFieldsOutline(layout);
        AddParameterOutline(layout);
        AddRunningTotalOutline(layout);
        AddRecordSortOutline(layout);
        if (previousGroupNode != null)
        {
            previousGroupNode.IsSelected = true;
            return;
        }
        int sectionIndex = keep == null && keepSection != null ? Array.FindIndex(layout.Sections, s => s.Id == keepSection) : -1;
        if (sectionIndex >= 0)
        {
            if (nodes[sectionIndex].Tag is int) nodes[sectionIndex].IsSelected = true;
            Select(null, null, layout.Sections[sectionIndex]);
            return;
        }
        var first = keep ?? visuals.Keys.FirstOrDefault(o => o.Editable) ?? visuals.Keys.FirstOrDefault();
        if (first != null) visuals[first].Node.IsSelected = true;
        Select(first);
    }

    private static Brush? ColorBrush(string? value)
    {
        if (value == null || value.Length != 7 || value[0] != '#' ||
            !int.TryParse(value.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb)) return null;
        return new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }

    private static Run ElementRun(TemplateTextElement element)
    {
        var face = element.Font;
        var run = new Run(element.Text) { FontSize = Math.Max(1, Math.Min(400, face.Size)) * 96d / 72,
            FontWeight = face.Bold ? FontWeights.Bold : FontWeights.Normal, FontStyle = face.Italic ? FontStyles.Italic : FontStyles.Normal,
            Foreground = ColorBrush(element.Color) ?? Brushes.Black };
        if (InstalledFonts.TryGetValue(face.Family, out var family)) run.FontFamily = family;
        var lines = new TextDecorationCollection();
        if (face.Underline) lines.Add(TextDecorations.Underline);
        if (face.Strikeout) lines.Add(TextDecorations.Strikethrough);
        run.TextDecorations = lines;
        return run;
    }

    private void AddObject(TreeViewItem section, Canvas[] bands, double[] starts, int index, TemplateObject obj, RowValue? row)
    {
        var node = new TreeViewItem { Tag = obj, Header = ObjectTitle(obj, TextOf(obj)), ToolTip = obj.Name };
        if (obj.Id.Length > 0) AutomationProperties.SetAutomationId(node, "RptStudioObject" + obj.Id);
        if (row != null)
        {
            string status = row.Hidden || bands[index].Visibility != Visibility.Visible
                ? "Suppressed in row preview" : "Visible in row preview";
            if (!string.IsNullOrEmpty(row.Color)) status += " · Color " + row.Color;
            if (!string.IsNullOrEmpty(row.Background)) status += " · Background " + row.Background;
            if (row.Bold.HasValue) status += row.Bold.Value ? " · Bold" : " · Regular";
            if (row.Italic.HasValue) status += row.Italic.Value ? " · Italic" : "";
            AutomationProperties.SetItemStatus(node, status);
        }
        section.Items.Add(node);
        var text = new TextBlock
        {
            Text = row?.Text ?? TextOf(obj), Foreground = ColorBrush(row?.Color ?? obj.Color) ?? Brushes.Black,
            Background = ColorBrush(row?.Background ?? obj.Background), FontSize = Math.Max(1, Math.Min(400, obj.FontSize ?? 10)) * 96d / 72,
            FontWeight = (row?.Bold ?? obj.Bold) ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = (row?.Italic ?? obj.Italic) ? FontStyles.Italic : FontStyles.Normal,
            TextDecorations = obj.Underline ? TextDecorations.Underline : null,
            TextAlignment = obj.Alignment switch { "Center" => TextAlignment.Center, "Right" => TextAlignment.Right, _ => TextAlignment.Left },
            TextWrapping = obj.Text.Contains("\n") ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        if (obj.FontName != null && InstalledFonts.TryGetValue(obj.FontName, out var family)) text.FontFamily = family;
        var font = edits.Fonts.TryGetValue(obj.Id, out var changedFont) ? changedFont : obj.Font;
        if (font != null)
        {
            if (InstalledFonts.TryGetValue(font.Family, out var face)) text.FontFamily = face;
            text.FontSize = Math.Max(1, Math.Min(400, font.Size)) * 96d / 72;
            text.FontWeight = (row?.Bold ?? font.Bold) ? FontWeights.Bold : FontWeights.Normal;
            text.FontStyle = (row?.Italic ?? font.Italic) ? FontStyles.Italic : FontStyles.Normal;
            var decorations = new TextDecorationCollection();
            if (font.Underline) decorations.Add(TextDecorations.Underline);
            if (font.Strikeout) decorations.Add(TextDecorations.Strikethrough);
            text.TextDecorations = decorations;
        }
        string? FormatValue(string key) => row?.Styles != null && row.Styles.TryGetValue(key, out var v) ? v : null;
        if (double.TryParse(FormatValue("FontSize"), NumberStyles.Float, CultureInfo.InvariantCulture, out double points)) text.FontSize=points*96d/72;
        if (FormatValue("FontName") is string familyName && InstalledFonts.TryGetValue(familyName,out var rowFace)) text.FontFamily=rowFace;
        if (FormatValue("Alignment") is string alignment && Enum.TryParse<TextAlignment>(alignment,out var a)) text.TextAlignment=a;
        if (FormatValue("VerticalAlignment") is string vertical) text.VerticalAlignment=vertical=="Bottom" ? VerticalAlignment.Bottom : vertical=="Middle" ? VerticalAlignment.Center : VerticalAlignment.Top;
        if (FormatValue("Underline") != null || FormatValue("Strikeout") != null)
        {
            var lines=new TextDecorationCollection();
            if (FormatValue("Underline") is string u ? u=="true" : font?.Underline??obj.Underline) lines.Add(TextDecorations.Underline);
            if (FormatValue("Strikeout") is string st ? st=="true" : font?.Strikeout==true) lines.Add(TextDecorations.Strikethrough);
            text.TextDecorations=lines;
        }
        var box = Bounds(obj);
        // The runs of a text with several styles, or the lines of a caption that differ. Such lines are no elements to select.
        if (row == null && (obj.TextElements ?? (TextOf(obj) == obj.Text ? obj.CaptionLines : null)) is { Length: > 0 } elements)
        {
            text.Inlines.Clear();
            text.TextDecorations = null;
            int paragraph = 0;
            foreach (var element in elements)
            {
                while (paragraph < element.Paragraph) { text.Inlines.Add(new LineBreak()); paragraph++; }
                text.Inlines.Add(ElementRun(element));
                if (obj.TextElements == null) continue;
                element.Owner = obj;
                var elementNode = new TreeViewItem { Tag = element, Header = (element.Index + 1) + ". " +
                    (string.IsNullOrWhiteSpace(element.Text) ? "(blank text)" : element.Text.Trim()) };
                AutomationProperties.SetAutomationId(elementNode, "RptStudioTextElement" + obj.Id + "." + element.Index);
                node.Items.Add(elementNode);
                var menu = new ContextMenu();
                void AddCommand(string header, string id)
                {
                    var command = new MenuItem { Header = header };
                    AutomationProperties.SetAutomationId(command, id);
                    command.Click += (_, _) => { elementNode.IsSelected = true; _ = OpenObjectFormatAsync(); };
                    menu.Items.Add(command);
                }
                AddCommand("Text Formatting…", "RptStudioTextFormatting");
                if (element.IsField) AddCommand("Format Embedded Field…", "RptStudioFormatEmbeddedField");
                if (CanFormatText(obj))
                {
                    var editAll = new MenuItem { Header = "Edit Text Object…" };
                    AutomationProperties.SetAutomationId(editAll, "RptStudioEditTextElements");
                    editAll.Click += (_, _) => { node.IsSelected = true; _ = OpenTextObjectAsync(); };
                    menu.Items.Add(editAll);
                }
                menu.Opened += (_, _) => elementNode.IsSelected = true;
                elementNode.ContextMenu = menu;
                text.Inlines.LastInline.ContextMenu = menu;
            }
        }
        if (obj.Look != null) PlaceText(text, obj, FormatValue("VerticalAlignment") ?? obj.Look.VerticalAlignment);
        var frame = new ControlFrame(this, obj)
        {
            Child = text, Background = Brushes.Transparent, BorderBrush = Brushes.SlateGray, ClipToBounds = true,
            Width = Math.Max(1, box.Width / 15d), Height = obj.Stroke?.EndsAtTop == true ? 1 : Math.Max(1, box.Height / 15d),
            BorderThickness = Outline(obj), ToolTip = FormatValue("ToolTip") ?? FormatValue("Hyperlink") ?? obj.Name, RenderTransform = new TranslateTransform()
        };
        if (obj.PictureId != null && current.Pictures.TryGetValue(obj.PictureId, out var picture) && picture.DataUrl is string url)
        {
            var bitmap = DecodePicture(url);
            if (bitmap != null)
            {
                var image = new Image { Source = bitmap, Stretch = Stretch.Fill };
                AutomationProperties.SetName(image, obj.Name);
                frame.Child = image;
            }
        }
        AutomationProperties.SetName(frame, obj.Name.Length > 0 ? obj.Name : obj.Kind);
        if (obj.Id.Length > 0) AutomationProperties.SetAutomationId(frame, "RptStudioCanvas" + obj.Id);
        node.ContextMenu = objectMenu;
        WireObject(frame, obj);
        Canvas.SetLeft(frame, box.Left / 15d);
        Canvas.SetTop(frame, box.Top / 15d);
        frame.Visibility = row?.Hidden == true ? Visibility.Collapsed : Visibility.Visible;
        // The fill and the shadow lie behind the picture.
        if (row?.Hidden != true && obj.Kind is "Picture" or "OLE object" or "BLOB field") DrawPictureFrame(obj, frame, bands[index], box, row);
        bands[index].Children.Add(frame);
        if (obj.Stroke != null && row?.Hidden != true && bands[index].Visibility == Visibility.Visible) DrawShape(obj, frame, bands, starts, index, box, row?.Background);
        visuals.Add(obj, (node, frame, text));
    }

    // A turned object reads upwards (90 degrees) or downwards (270 degrees). The top of its text is then at a side.
    private static void PlaceText(TextBlock text, TemplateObject obj, string? vertical)
    {
        var look = obj.Look!;
        double left = Math.Max(0, look.LeftIndent) / 15d;
        text.Padding = new Thickness(Math.Max(0, left + look.FirstIndent / 15d), 0, Math.Max(0, look.RightIndent) / 15d, 0);
        if (look.Rotation == 0)
        {
            text.VerticalAlignment = vertical == "Bottom" ? VerticalAlignment.Bottom : vertical == "Middle" ? VerticalAlignment.Center : VerticalAlignment.Top;
            return;
        }
        text.LayoutTransform = new RotateTransform(look.Rotation == 90 ? -90 : 90);
        text.VerticalAlignment = VerticalAlignment.Stretch;
        text.TextWrapping = obj.Kind == "Field" || obj.Bounds.Width / 15d <= (obj.FontSize ?? 10) * 2 ? TextWrapping.NoWrap : TextWrapping.Wrap;
        text.HorizontalAlignment = vertical == "Middle" ? HorizontalAlignment.Center
            : vertical == "Bottom" == (look.Rotation == 90) ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    }

    // The print stands a picture's frame 1.5 pt outside the picture, on each side that has a line.
    private static void DrawPictureFrame(TemplateObject obj, Border picture, Canvas band, TemplateBounds box, RowValue? row)
    {
        var stored = obj.Look?.Frame;
        string? Row(string key) => row?.Styles != null && row.Styles.TryGetValue(key, out var value) ? value : null;
        string? left = Edge(Row("LeftLine") ?? stored?.Left), right = Edge(Row("RightLine") ?? stored?.Right);
        string? top = Edge(Row("TopLine") ?? stored?.Top), bottom = Edge(Row("BottomLine") ?? stored?.Bottom);
        var fill = ColorBrush(row?.Background ?? stored?.Fill);
        var ink = ColorBrush(Row("BorderColor") ?? stored?.Color) ?? Brushes.Black;
        bool shadow = Row("DropShadow") is string shade ? shade == "true" : stored?.Shadow == true;
        double x = box.Left / 15d, y = box.Top / 15d, width = box.Width / 15d, height = box.Height / 15d;
        double x1 = x - (left == null ? 0 : 2), x2 = x + width + (right == null ? 0 : 2), y1 = y - (top == null ? 0 : 2), y2 = y + height + (bottom == null ? 0 : 2);
        if (shadow)
        {
            Fill(x + 2.13, y + height + 2, width + 4, 4.13, Brushes.Black);
            Fill(x + width + 2, y + 2.13, 4.13, height + 4, Brushes.Black);
        }
        if (fill != null) Fill(x1, y1, x2 - x1, y2 - y1, fill);
        if (left != null) Line(left, x1, y1, x1, y2);
        if (right != null) Line(right, x2, y1, x2, y2);
        if (top != null) Line(top, x1, y1, x2, y1);
        if (bottom != null) Line(bottom, x1, y2, x2, y2);

        static string? Edge(string? line) => line == "None" ? null : line;
        void Fill(double fromX, double fromY, double w, double h, Brush brush) =>
            Place(new System.Windows.Shapes.Rectangle { Width = Math.Max(1, w), Height = Math.Max(1, h), Fill = brush }, fromX, fromY);
        void Line(string pattern, double fromX, double fromY, double toX, double toY)
        {
            var line = new System.Windows.Shapes.Line { X2 = toX - fromX, Y2 = toY - fromY, Stroke = ink, StrokeThickness = 1.33 };
            if (pattern == "Dashed") line.StrokeDashArray = new DoubleCollection { 4, 2 };
            if (pattern == "Dotted") line.StrokeDashArray = new DoubleCollection { 1, 2 };
            Place(line, fromX, fromY);
        }
        // The frame moves with the picture and leaves every click to it.
        void Place(System.Windows.Shapes.Shape shape, double fromX, double fromY)
        {
            shape.IsHitTestVisible = false;
            shape.RenderTransform = picture.RenderTransform;
            Canvas.SetLeft(shape, fromX);
            Canvas.SetTop(shape, fromY);
            band.Children.Add(shape);
        }
    }

    private Thickness Outline(TemplateObject obj)
    {
        if (obj.GridId != null)
        {
            var grid = current.Sections.SelectMany(s => s.Objects).FirstOrDefault(o => o.Id == obj.GridId)?.CrossTab;
            if ((edits.Grids.TryGetValue(obj.GridId, out var opt) ? opt : grid?.Options)?.ShowGrid == true) return new Thickness(.5);
        }
        return new Thickness(0);
    }

    private static BitmapSource? DecodePicture(string url)
    {
        int comma = url.IndexOf(',');
        if (comma < 0) return null;
        try
        {
            using var input = new MemoryStream(Convert.FromBase64String(url.Substring(comma + 1)));
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = input;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is FormatException || e is IOException || e is NotSupportedException || e is ArgumentException)
        {
            return null;
        }
    }

    private void DrawShape(TemplateObject obj, Border frame, Canvas[] bands, double[] starts, int first, TemplateBounds box, string? rowFill)
    {
        var stroke = obj.Stroke!;
        edits.DrawingStyles.TryGetValue(obj.Id, out var style);
        int pattern = style?.Pattern ?? stroke.Style;
        string? fill = rowFill ?? (style == null ? obj.Background : style.Fill);
        int last = !stroke.EndsAtTop && stroke.EndSection is int e && e > first && e < bands.Length ? e : first;
        double top = starts[first] + box.Top / 15d, width = box.Width / 15d;
        double height = stroke.EndsAtTop ? 0 : last == first ? box.Height / 15d : Math.Max(0, starts[last] + stroke.EndBottom / 15d - top);
        var brush = ColorBrush(style?.Color ?? stroke.Color) ?? Brushes.Black;
        double thickness = Diagonal(obj) && pattern is 3 or 4 ? .65 : Math.Max(.65, (style?.WidthTwips ?? stroke.Twips) / 15d);
        double pen = pattern == 2 ? thickness / 3 : thickness;
        for (int i = first; i <= last; i++)
        {
            void AddMark(System.Windows.Shapes.Shape mark, double x, double y, bool hitTarget = false)
            {
                mark.Stroke = hitTarget ? Brushes.Transparent : pattern == 0 ? null : brush;
                mark.StrokeThickness = hitTarget ? Math.Max(7, thickness) : pen;
                if (!hitTarget && pattern == 3) mark.StrokeDashArray = new DoubleCollection { 4, 2 };
                if (!hitTarget && pattern == 4) mark.StrokeDashArray = new DoubleCollection { 1, 2 };
                mark.RenderTransform = frame.RenderTransform;
                WireObject(mark, obj);
                Canvas.SetLeft(mark, box.Left / 15d + x); Canvas.SetTop(mark, top - starts[i] + y);
                bands[i].Children.Add(mark);
            }
            if (obj.Kind == "Box")
            {
                AddMark(new System.Windows.Shapes.Rectangle { Width = Math.Max(1, width), Height = Math.Max(1, height), Fill = ColorBrush(fill) }, 0, 0);
                if (pattern == 2 && width > 4 * pen && height > 4 * pen)
                    AddMark(new System.Windows.Shapes.Rectangle { Width = width - 4 * pen, Height = height - 4 * pen }, 2 * pen, 2 * pen);
            }
            else
            {
                System.Windows.Shapes.Line Line() => new() { X1 = 0, X2 = width, Y1 = stroke.Rising ? height : 0, Y2 = stroke.Rising ? 0 : height };
                double length = Math.Max(1, Math.Sqrt(width * width + height * height));
                double dx = pattern == 2 ? (stroke.Rising ? height : -height) * pen / length : 0;
                double dy = pattern == 2 ? width * pen / length : 0;
                if (!showingPreview) AddMark(Line(), 0, 0, hitTarget:true);
                AddMark(Line(), dx, dy);
                if (pattern == 2) AddMark(Line(), -dx, -dy);
            }
        }
    }

    private static string ObjectTitle(TemplateObject obj, string value) =>
        (obj.Kind == "Text" || obj.Kind == "Field heading" || obj.Name.Length == 0) && !string.IsNullOrWhiteSpace(value) ? value :
        obj.Name.Length > 0 ? obj.Name : obj.Kind;

    private void Select(TemplateObject? obj, TemplateGroup? group = null, TemplateSection? section = null, TemplateRecordSort? recordSort = null)
    {
        bool sameObject = obj != null && ReferenceEquals(obj, selected);
        // Another selection ends the sidebar caption change, even while the label keeps the focus.
        if (!sameObject) SealCaptionSession();
        if (selected != null && visuals.TryGetValue(selected, out var previous))
        {
            previous.Frame.BorderThickness = Outline(selected);
            previous.Frame.BorderBrush = Brushes.SlateGray;
        }
        selected = obj;
        selectedGroup = group;
        selectedSection = section;
        selectedRecordSort = recordSort;
        updating = true;
        label.IsReadOnly = obj == null || !obj.Editable || readOnly;
        label.AcceptsReturn = obj?.CanEditParagraphs == true;
        // Reselecting the same object with the same text keeps the label's own keystroke Undo.
        string labelText = obj == null ? "" : TextOf(obj);
        if (!sameObject || label.Text != labelText)
        {
            label.IsUndoEnabled = false;
            label.Text = labelText;
            label.IsUndoEnabled = true;
        }
        string labelName = obj?.Kind is "Chart" or "Map" ? obj.Kind + " title" : "Label text";
        caption.Content = "_" + labelName;
        AutomationProperties.SetName(label, labelName);
        description.Text = obj != null
            ? (obj.Name.Length == 0 ? obj.Kind : obj.Name + " · " + obj.Kind)
                + (string.IsNullOrEmpty(obj.Binding) ? "" : "\n" + obj.Binding)
                + (string.IsNullOrEmpty(obj.Detail) ? "" : "\n" + obj.Detail)
            : section != null ? section.Name : "Select a report object.";
        string? activeSuppress = ActiveSuppressFormula(obj);
        if (!string.IsNullOrEmpty(activeSuppress))
            description.Text += "\nSuppress when" + (obj!.SuppressSyntax != null ? " (" + obj.SuppressSyntax + ")" : "") + ": " + activeSuppress;
        UpdateInspector(obj);
        ShowGroup(group);
        ShowRecordSort(recordSort);
        ShowFormatRules(obj, section);
        foreach (var rule in ActiveFormatRules(obj, section))
            description.Text += "\n" + rule.Label + " (" + rule.Syntax + "): " + ActiveFormatFormula(rule);
        updating = false;
        if (obj != null)
        {
            var frame = visuals[obj].Frame;
            frame.BorderBrush = Brushes.RoyalBlue;
            frame.BorderThickness = new Thickness(1);
        }
        formatObjectButton.Content = FormatCaption;
        PropertySelectionChanged?.Invoke();
    }

    private void ChangeText()
    {
        if (updating || selected == null || label.IsReadOnly) return;
        var obj = selected;
        if (label.Text == TextOf(obj)) return;
        if (!SetCaption(obj, label.Text)) Select(obj);
    }

    // The sidebar label and Edit Text Object both change a caption here. They share the
    // pending edits that the native save writes, the undo history and the dirty state.
    private bool SetCaption(TemplateObject obj, string text) => SetLabel(obj, SameCaption(text, obj.Text) ? null : text);

    // The engine stores each line as a paragraph and inspects captions with LF breaks. Typed
    // CRLF and pasted LF captions with the same lines are the same stored caption.
    private static bool SameCaption(string a, string b) => string.Equals(Lines(a, false), Lines(b, false), StringComparison.Ordinal);

    // pending is the pending label; null shows the stored caption again. The first change of a clean
    // report asks for the checkout, and every change from or to clean notifies the dirty state.
    // A typed change (record) joins the open caption change; Undo and Redo pass false.
    private bool SetLabel(TemplateObject obj, string? pending, bool record = true)
    {
        bool wasDirty = IsDirty;
        if (!wasDirty && pending != null && !canEdit()) return false;
        // The checkout can reload the report. Then this object is gone, and the change is not made.
        if (!visuals.TryGetValue(obj, out var visual)) return false;
        string before = CaptionOf(obj);
        if (pending == null) edits.Labels.Remove(obj.Id);
        else edits.Labels[obj.Id] = pending;
        if (record) TrackCaption(obj, before);
        string text = TextOf(obj);
        visual.Text.Text = text;
        visual.Node.Header = ObjectTitle(obj, text);
        if (wasDirty != IsDirty) dirtyChanged(IsDirty);
        return true;
    }

    // A caption change that is not yet an undo step, because its inline box or sidebar label is still
    // in use. It keeps captions, not pending labels, so the step also applies after Save has made the
    // typed caption the stored one.
    private sealed class CaptionSession(string scope, TemplateObject obj, string before)
    {
        public string Scope { get; } = scope;
        public string Id { get; } = obj.Id;
        public int? Placement { get; } = obj.FormatIndex;
        public string Before { get; } = before;
        public string After { get; set; } = before;
    }

    private CaptionSession? captionSession;

    private bool CaptionChanged => captionSession is { } session && !SameCaption(session.After, session.Before);

    private string CaptionOf(TemplateObject obj) => edits.Labels.TryGetValue(obj.Id, out var pending) ? pending : obj.Text;

    // All typed changes to one object, until its box or label is left, make one step.
    private void TrackCaption(TemplateObject obj, string before)
    {
        string scope = Selection.Scope;
        if (captionSession is { } open && (open.Id != obj.Id || open.Scope != scope)) SealCaptionSession();
        captionSession ??= new CaptionSession(scope, obj, before);
        captionSession.After = CaptionOf(obj);
    }

    // Puts the open caption change into the undo history. A change that came back to its
    // starting caption, such as Escape, adds no step and keeps the redo steps.
    private void SealCaptionSession()
    {
        if (captionSession is not { } session) return;
        captionSession = null;
        if (SameCaption(session.After, session.Before)) return;
        history.Record(() => RestoreCaption(session, session.Before), () => RestoreCaption(session, session.After));
    }

    // Adding paragraphs changes the record offsets used in later object IDs. The placement
    // ordinal survives a text save and identifies the same object in its report or subreport.
    // The caption is compared with the stored one of the loaded revision; the pane then compares
    // a staged revision and its pending edits with the saved file.
    private bool RestoreCaption(CaptionSession session, string caption)
    {
        var scope = documents.Items.Cast<TemplateSubreport>().FirstOrDefault(d => d.Id == session.Scope);
        if (scope == null) return MissingHistoryTarget();
        documents.SelectedItem = scope;
        var obj = session.Placement is int index ? visuals.Keys.FirstOrDefault(o => o.FormatIndex == index)
            : visuals.Keys.FirstOrDefault(o => o.Id == session.Id);
        if (obj == null || !obj.Editable) return MissingHistoryTarget();
        if (!SetLabel(obj, SameCaption(caption, obj.Text) ? null : caption, record: false)) return false;
        var node = visuals[obj].Node;
        if (node.IsSelected) Select(obj);
        else node.IsSelected = true;
        node.BringIntoView();
        return true;
    }

    public void MarkWritable()
    {
        readOnly = false;
        UpdateToolbar(current);
        SyncDatabaseFieldsOutline(current);
        Select(selected, selectedGroup, selectedSection, selectedRecordSort);
    }

    public void ShowError(string message) { description.Text = message; toolsToggle.IsChecked = true; }

    // Give keyboard focus back to an outline node after a modal dialog. A dialog that changed the
    // report rebuilt the outline while it was open, and WPF adds the new nodes to the visual tree only
    // in its next layout pass. That pass has not run when ShowDialog returns, and a node outside the
    // visual tree cannot take keyboard focus, so lay the outline out first.
    private void FocusAfterDialog(TreeViewItem node)
    {
        tree.UpdateLayout();
        node.Focus();
    }
}
