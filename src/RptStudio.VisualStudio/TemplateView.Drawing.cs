using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly WrapPanel drawingPanel = new() { Margin = new Thickness(0, 4, 0, 4) };
    private readonly ComboBox linePattern = new();
    private static readonly string[] Patterns = { "None", "Solid", "Double", "Dashed", "Dotted" };
    private static readonly string[] DiagonalPatterns = { "Single", "Dashed", "Dotted" };
    private readonly TextBlock lineHint = new() { TextWrapping = TextWrapping.Wrap,
        Text = "SAP’s designer may straighten this line. Dashed and dotted lines print at width 0." };
    private string singleWidth = "";
    private readonly TextBox lineWidth = new() { Width = 54 };
    private readonly TextBox lineColor = new() { Width = 75, MaxLength = 7 };
    private readonly TextBox fillColor = new() { Width = 75, MaxLength = 7 };
    private readonly Label fillLabel = new() { Content = "Fill (blank for none)" };
    private readonly Action<TemplateDestination> setDestination;
    private readonly WrapPanel destinationPanel = new();
    private readonly ComboBox endSection = new();
    private readonly TextBox endOffset = new() { Width = 68 };

    private void BuildDrawingInspector(Panel inspector)
    {
        void Field(string name, Control input, string id)
        {
            drawingPanel.Children.Add(new Label { Content = name, Target = input });
            AutomationProperties.SetAutomationId(input, id);
            drawingPanel.Children.Add(input);
        }
        Field("Line pattern", linePattern, "RptStudioLinePattern");
        Field("Width (twips)", lineWidth, "RptStudioLineWidth");
        Field("Line color", lineColor, "RptStudioLineColor");
        fillLabel.Target = fillColor;
        drawingPanel.Children.Add(fillLabel);
        AutomationProperties.SetAutomationId(fillColor, "RptStudioFillColor");
        drawingPanel.Children.Add(fillColor);
        var apply = new Button { Content = "Apply drawing style" };
        AutomationProperties.SetAutomationId(apply, "RptStudioApplyDrawingStyle");
        apply.Click += (_, _) => ApplyDrawingStyle();
        drawingPanel.Children.Add(apply);
        inspector.Children.Add(drawingPanel);
        inspector.Children.Add(lineHint);
        linePattern.SelectionChanged += (_, _) =>
        {
            if (linePattern.ItemsSource != DiagonalPatterns) return;
            if (lineWidth.IsEnabled) singleWidth = lineWidth.Text;
            bool dashed = linePattern.SelectedIndex is 1 or 2;
            lineWidth.IsEnabled = !dashed;
            lineWidth.Text = dashed ? "0" : singleWidth;
        };
        destinationPanel.Children.Add(new Label { Content = "End section", Target = endSection });
        AutomationProperties.SetAutomationId(endSection, "RptStudioEndSection");
        destinationPanel.Children.Add(endSection);
        destinationPanel.Children.Add(new Label { Content = "End offset (twips)", Target = endOffset });
        AutomationProperties.SetAutomationId(endOffset, "RptStudioEndOffset");
        destinationPanel.Children.Add(endOffset);
        var update = new Button { Content = "Apply drawing destination" };
        AutomationProperties.SetAutomationId(update, "RptStudioApplyDestination");
        update.Click += (_, _) => ApplyDestination();
        destinationPanel.Children.Add(update);
        inspector.Children.Add(destinationPanel);
    }

    private void ShowDestination(TemplateObject? obj)
    {
        destinationPanel.Visibility = obj?.CanSetDestination == true ? Visibility.Visible : Visibility.Collapsed;
        if (obj?.CanSetDestination != true) return;
        destinationPanel.IsEnabled = !readOnly && !showingPreview;
        int first = Array.FindIndex(current.Sections, section => section.Objects.Contains(obj));
        endSection.Items.Clear();
        for (int i = first; i >= 0 && i < current.Sections.Length && i <= short.MaxValue; i++)
        {
            var item = new ComboBoxItem { Content = (i + 1) + ". " + current.Sections[i].Name, Tag = i };
            AutomationProperties.SetAutomationId(item, "RptStudioEndSection" + i.ToString(CultureInfo.InvariantCulture));
            endSection.Items.Add(item);
        }
        endSection.SelectedIndex = (obj.Stroke!.EndSection ?? first) - first;
        endOffset.Text = CurrentEndY(obj).ToString(CultureInfo.CurrentCulture);
    }

    private long CurrentEndY(TemplateObject obj)
    {
        var bounds = Bounds(obj);
        return bounds.SameAs(obj.Bounds) ? obj.Endpoint!.Y : obj.Endpoint!.At(obj, bounds).Y;
    }

    private void ApplyDestination()
    {
        if (readOnly || showingPreview || selected is not { CanSetDestination: true } obj ||
            endSection.SelectedItem is not ComboBoxItem { Tag: int target }) return;
        if (!int.TryParse(endOffset.Text, out int bottom) || bottom < 0)
        {
            description.Text = "Enter a nonnegative end offset in twips.";
            return;
        }
        int first = Array.FindIndex(current.Sections, section => section.Objects.Contains(obj));
        if (target == (obj.Stroke!.EndSection ?? first) && bottom == CurrentEndY(obj)) return;
        setDestination(new TemplateDestination { Id = obj.Id, Section = target, BottomTwips = bottom });
    }

    private void ShowDrawingStyle(TemplateObject? obj)
    {
        bool diagonal = obj != null && Diagonal(obj);
        lineHint.Visibility = diagonal ? Visibility.Visible : Visibility.Collapsed;
        drawingPanel.Visibility = obj?.DrawingStyle == null ? Visibility.Collapsed : Visibility.Visible;
        if (obj?.DrawingStyle == null) return;
        drawingPanel.IsEnabled = !readOnly && !showingPreview;
        var style = edits.DrawingStyles.TryGetValue(obj.Id, out var pending) ? pending : obj.DrawingStyle;
        linePattern.ItemsSource = diagonal ? DiagonalPatterns : Patterns;
        linePattern.SelectedIndex = diagonal ? style.Pattern switch { 1 => 0, 3 => 1, 4 => 2, _ => -1 } : style.Pattern;
        singleWidth = style.WidthTwips.ToString(CultureInfo.CurrentCulture);
        bool dashed = diagonal && style.Pattern is 3 or 4;
        lineWidth.IsEnabled = !dashed;
        lineWidth.Text = dashed ? "0" : singleWidth;
        lineColor.Text = style.Color;
        fillLabel.Visibility = fillColor.Visibility = obj.Kind == "Box" ? Visibility.Visible : Visibility.Collapsed;
        fillColor.Text = style.Fill ?? "";
    }

    private void ApplyDrawingStyle()
    {
        if (readOnly || showingPreview || selected is not { DrawingStyle: { } original } obj) return;
        string color = lineColor.Text.Trim().ToUpperInvariant();
        string fill = fillColor.Text.Trim().ToUpperInvariant();
        if (!int.TryParse(lineWidth.Text, out int width) || width < 0 || linePattern.SelectedIndex < 0 ||
            ColorBrush(color) == null || (fill.Length > 0 && ColorBrush(fill) == null))
        {
            description.Text = "Enter a nonnegative width in twips and colors in #RRGGBB format.";
            return;
        }
        int pattern = Diagonal(obj) ? linePattern.SelectedIndex switch { 0 => 1, 1 => 3, _ => 4 } : linePattern.SelectedIndex;
        var style = new TemplateDrawingStyle { Pattern = pattern, Color = color,
            WidthTwips = width, Fill = obj.Kind == "Box" && fill.Length > 0 ? fill : null };
        var previous = edits.DrawingStyles.TryGetValue(obj.Id, out var pending) ? pending : original;
        if (style.SameAs(previous)) return;
        string scope = Selection.Scope, id = obj.Id;
        int? placement = obj.FormatIndex;
        if (!SetStyle(scope, placement, id, style)) return;
        RecordGroupEdit(() => SetStyle(scope, placement, id, previous), () => SetStyle(scope, placement, id, style));
    }

    // Saving a caption with more paragraphs moves the record IDs of later objects. The placement
    // ordinal survives that save, so Undo and Redo find the drawing by placement.
    private bool SetStyle(string scopeId, int? placement, string id, TemplateDrawingStyle style)
    {
        var scope = documents.Items.Cast<TemplateSubreport>().FirstOrDefault(s => s.Id == scopeId);
        if (scope == null) return MissingHistoryTarget();
        documents.SelectedItem = scope;
        var objects = scope.Layout.Sections.SelectMany(section => section.Objects);
        var obj = placement is int index ? objects.FirstOrDefault(o => o.FormatIndex == index) : objects.FirstOrDefault(o => o.Id == id);
        if (obj?.DrawingStyle == null) return MissingHistoryTarget();
        bool wasDirty = IsDirty;
        if (!wasDirty && !canEdit()) { ShowDrawingStyle(obj); return false; }
        if (style.SameAs(obj.DrawingStyle)) edits.DrawingStyles.Remove(obj.Id);
        else edits.DrawingStyles[obj.Id] = style;
        Render(current, obj);
        if (wasDirty != IsDirty) dirtyChanged(IsDirty);
        return true;
    }
}
