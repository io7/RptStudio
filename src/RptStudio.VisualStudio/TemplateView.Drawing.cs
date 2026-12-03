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
    private readonly ComboBox linePattern = new() { ItemsSource = new[] { "None", "Solid", "Double", "Dashed", "Dotted" } };
    private readonly TextBox lineWidth = new() { Width = 54 };
    private readonly TextBox lineColor = new() { Width = 75, MaxLength = 7 };
    private readonly TextBox fillColor = new() { Width = 75, MaxLength = 7 };
    private readonly Label fillLabel = new() { Content = "Fill (blank for none)" };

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
    }

    private void ShowDrawingStyle(TemplateObject? obj)
    {
        drawingPanel.Visibility = obj?.DrawingStyle == null ? Visibility.Collapsed : Visibility.Visible;
        if (obj?.DrawingStyle == null) return;
        drawingPanel.IsEnabled = !readOnly && !showingPreview;
        var style = edits.DrawingStyles.TryGetValue(obj.Id, out var pending) ? pending : obj.DrawingStyle;
        linePattern.SelectedIndex = style.Pattern;
        lineWidth.Text = style.WidthTwips.ToString(CultureInfo.CurrentCulture);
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
        var style = new TemplateDrawingStyle { Pattern = linePattern.SelectedIndex, Color = color,
            WidthTwips = width, Fill = obj.Kind == "Box" && fill.Length > 0 ? fill : null };
        var previous = edits.DrawingStyles.TryGetValue(obj.Id, out var pending) ? pending : original;
        if (style.SameAs(previous)) return;
        string scope = Selection.Scope;
        if (!SetStyle(scope, obj.Id, style)) return;
        RecordGroupEdit(() => SetStyle(scope, obj.Id, previous), () => SetStyle(scope, obj.Id, style));
    }

    private bool SetStyle(string scopeId, string id, TemplateDrawingStyle style)
    {
        var scope = documents.Items.Cast<TemplateSubreport>().First(s => s.Id == scopeId);
        documents.SelectedItem = scope;
        var obj = scope.Layout.Sections.SelectMany(section => section.Objects).Single(o => o.Id == id);
        bool wasDirty = IsDirty;
        if (!wasDirty && !canEdit()) { ShowDrawingStyle(obj); return false; }
        if (style.SameAs(obj.DrawingStyle!)) edits.DrawingStyles.Remove(id);
        else edits.DrawingStyles[id] = style;
        Render(current, obj);
        if (wasDirty != IsDirty) dirtyChanged(IsDirty);
        return true;
    }
}
