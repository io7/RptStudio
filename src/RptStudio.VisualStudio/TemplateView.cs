using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;

namespace RptStudio.VisualStudio;

internal sealed class TemplateView : UserControl
{
    private static readonly Dictionary<string, FontFamily> InstalledFonts = Fonts.SystemFontFamilies
        .GroupBy(font => font.Source, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
    private readonly TreeView tree = new();
    private readonly StackPanel paper = new() { Background = Brushes.White, Margin = new Thickness(18), MinHeight = 350 };
    private readonly TextBox label = new() { MaxLength = 2048, MinWidth = 140, MaxWidth = 640, Padding = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock description = new();
    private readonly Dictionary<TemplateObject, (TreeViewItem Node, Border Frame, TextBlock Text)> visuals = new();
    private readonly Dictionary<string, string> edits = new(StringComparer.Ordinal);
    private readonly Func<bool> canEdit;
    private readonly Action<bool> dirtyChanged;
    private TemplateObject? selected;
    private bool updating;
    private bool readOnly;

    public bool IsDirty => edits.Count != 0;
    public Dictionary<string, string> Changes() => new(edits, StringComparer.Ordinal);

    public TemplateView(Func<bool> canEdit, Action<bool> dirtyChanged)
    {
        this.canEdit = canEdit;
        this.dirtyChanged = dirtyChanged;
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(205), MinWidth = 100 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        var outline = new DockPanel { Margin = new Thickness(6) };
        var title = new TextBlock { Text = "Report outline", FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 4, 0, 8) };
        DockPanel.SetDock(title, Dock.Top);
        outline.Children.Add(title);
        tree.BorderThickness = new Thickness(0);
        tree.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        tree.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        AutomationProperties.SetName(tree, "Report outline");
        tree.SelectedItemChanged += (_, e) => Select((e.NewValue as TreeViewItem)?.Tag as TemplateObject);
        outline.Children.Add(tree);
        grid.Children.Add(outline);
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetColumn(splitter, 1);
        grid.Children.Add(splitter);

        var designer = new DockPanel();
        Grid.SetColumn(designer, 2);
        var inspector = new StackPanel { Margin = new Thickness(12) };
        description.Margin = new Thickness(0, 0, 0, 5);
        inspector.Children.Add(description);
        var caption = new Label { Content = "_Label text", Target = label, Padding = new Thickness(0, 0, 0, 3) };
        inspector.Children.Add(caption);
        AutomationProperties.SetName(label, "Label text");
        AutomationProperties.SetAutomationId(label, "RptStudioLabelText");
        label.TextChanged += (_, _) => ChangeText();
        inspector.Children.Add(label);
        DockPanel.SetDock(inspector, Dock.Bottom);
        designer.Children.Add(inspector);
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
    }

    public void ShowLayout(TemplateLayout layout, bool isReadOnly)
    {
        selected = null;
        readOnly = isReadOnly;
        edits.Clear();
        visuals.Clear();
        tree.Items.Clear();
        paper.Children.Clear();
        paper.Width = Math.Min(4800, Math.Max(240, layout.WidthTwips / 15d));
        foreach (var section in layout.Sections)
        {
            var node = new TreeViewItem { Header = section.Name, IsExpanded = true };
            tree.Items.Add(node);
            paper.Children.Add(new TextBlock
            {
                Text = section.Name + (section.Suppressed ? " (suppressed)" : ""),
                Background = Brushes.AliceBlue, Foreground = Brushes.DarkSlateGray,
                Padding = new Thickness(6, 2, 0, 2), FontSize = 11
            });
            var band = new Canvas { ClipToBounds = true };
            double height = section.HeightTwips;
            foreach (var obj in section.Objects)
            {
                height = Math.Max(height, (double)obj.Bounds.Top + obj.Bounds.Height);
                AddObject(node, band, obj);
            }
            band.Height = Math.Max(14, Math.Min(6000, height / 15d));
            paper.Children.Add(band);
        }
        var first = visuals.Keys.FirstOrDefault(o => o.Editable) ?? visuals.Keys.FirstOrDefault();
        if (first != null) visuals[first].Node.IsSelected = true;
        Select(first);
    }

    private static Brush? ColorBrush(string? value)
    {
        if (value == null || value.Length != 7 || value[0] != '#' ||
            !int.TryParse(value.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb)) return null;
        return new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }

    private void AddObject(TreeViewItem section, Canvas band, TemplateObject obj)
    {
        var node = new TreeViewItem { Tag = obj, Header = ObjectTitle(obj, obj.Text), ToolTip = obj.Name };
        section.Items.Add(node);
        var text = new TextBlock
        {
            Text = obj.Text, Foreground = ColorBrush(obj.Color) ?? Brushes.Black,
            Background = ColorBrush(obj.Background), FontSize = Math.Max(1, Math.Min(400, obj.FontSize ?? 10)) * 96d / 72,
            FontWeight = obj.Bold ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = obj.Italic ? FontStyles.Italic : FontStyles.Normal,
            TextDecorations = obj.Underline ? TextDecorations.Underline : null,
            TextAlignment = obj.Alignment switch { "Center" => TextAlignment.Center, "Right" => TextAlignment.Right, _ => TextAlignment.Left },
            TextWrapping = obj.Text.Contains("\n") ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        if (obj.FontName != null && InstalledFonts.TryGetValue(obj.FontName, out var family)) text.FontFamily = family;
        var frame = new Border
        {
            Child = text, Background = Brushes.Transparent, BorderBrush = Brushes.SlateGray, ClipToBounds = true,
            Width = Math.Max(2, obj.Bounds.Width / 15d), Height = Math.Max(2, obj.Bounds.Height / 15d),
            BorderThickness = Outline(obj), ToolTip = obj.Name
        };
        frame.MouseLeftButtonDown += (_, e) => { node.IsSelected = true; node.BringIntoView(); e.Handled = true; };
        Canvas.SetLeft(frame, obj.Bounds.Left / 15d);
        Canvas.SetTop(frame, obj.Bounds.Top / 15d);
        band.Children.Add(frame);
        visuals.Add(obj, (node, frame, text));
    }

    private static Thickness Outline(TemplateObject obj) => obj.Kind switch
    {
        "Line" => new Thickness(0, 1, 0, 0),
        "Box" => new Thickness(1),
        _ => new Thickness(0)
    };

    private static string ObjectTitle(TemplateObject obj, string value) =>
        obj.Kind == "Text" && !string.IsNullOrWhiteSpace(value) ? value : obj.Name;

    private void Select(TemplateObject? obj)
    {
        if (selected != null && visuals.TryGetValue(selected, out var previous))
        {
            previous.Frame.BorderThickness = Outline(selected);
            previous.Frame.BorderBrush = Brushes.SlateGray;
        }
        selected = obj;
        updating = true;
        label.IsUndoEnabled = false;
        label.IsReadOnly = obj == null || !obj.Editable || readOnly;
        label.Text = obj == null ? "" : edits.TryGetValue(obj.Name, out var text) ? text : obj.Text;
        label.IsUndoEnabled = true;
        description.Text = obj == null ? "Select a report object." :
            obj.Name + " · " + obj.Kind + (label.IsReadOnly ? " (read-only)" : "");
        updating = false;
        if (obj != null)
        {
            var frame = visuals[obj].Frame;
            frame.BorderBrush = Brushes.RoyalBlue;
            frame.BorderThickness = new Thickness(1);
        }
    }

    private void ChangeText()
    {
        if (updating || selected == null || label.IsReadOnly) return;
        var obj = selected;
        bool wasDirty = IsDirty;
        if (!wasDirty && label.Text != obj.Text && !canEdit()) { Select(obj); return; }
        if (label.Text == obj.Text) edits.Remove(obj.Name);
        else edits[obj.Name] = label.Text;
        visuals[obj].Text.Text = label.Text;
        visuals[obj].Node.Header = ObjectTitle(obj, label.Text);
        if (wasDirty != IsDirty) dirtyChanged(IsDirty);
    }

    public void AcceptChanges()
    {
        foreach (var obj in visuals.Keys.Where(o => o.Editable))
            if (edits.TryGetValue(obj.Name, out var text)) obj.Text = text;
        edits.Clear();
        if (readOnly) { readOnly = false; Select(selected); }
        dirtyChanged(false);
    }
}
