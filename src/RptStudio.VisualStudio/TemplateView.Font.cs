using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly WrapPanel fontPanel = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly ComboBox face = new() { IsEditable = true, Width = 144, MaxDropDownHeight = 250 };
    private readonly TextBox points = new() { Width = 44, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly CheckBox bold = new() { Content = "Bold" }, italic = new() { Content = "Italic" },
        underline = new() { Content = "Underline" }, strike = new() { Content = "Strikethrough" };

    private void BuildFontSelector(Panel inspector)
    {
        face.ItemsSource = InstalledFonts.Keys.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToArray();
        AutomationProperties.SetName(face, "Font family");
        AutomationProperties.SetAutomationId(face, "RptStudioFontFamily");
        AutomationProperties.SetName(points, "Size in points");
        AutomationProperties.SetAutomationId(points, "RptStudioFontPoints");
        AddPropertyField(fontPanel, "Font", face);
        AddPropertyField(fontPanel, "Points", points);
        foreach (var option in new[] { bold, italic, underline, strike })
        {
            option.Margin = new Thickness(0, 0, 12, 4);
            option.VerticalAlignment = VerticalAlignment.Center;
            fontPanel.Children.Add(option);
        }
        var apply = new Button { Content = "Apply font", Margin = new Thickness(0, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(apply, "RptStudioApplyFont");
        apply.Click += (_, _) => ApplyFont();
        fontPanel.Children.Add(apply);
        inspector.Children.Add(fontPanel);
    }

    private void ShowFont(TemplateObject? obj)
    {
        fontPanel.Visibility = obj?.Font == null ? Visibility.Collapsed : Visibility.Visible;
        fontPanel.IsEnabled = !readOnly;
        if (obj?.Font == null) return;
        var f = edits.Fonts.TryGetValue(obj.Id, out var change) ? change : obj.Font;
        face.Text = f.Family; points.Text = f.Size.ToString(CultureInfo.CurrentCulture);
        bold.IsChecked = f.Bold; italic.IsChecked = f.Italic; underline.IsChecked = f.Underline; strike.IsChecked = f.Strikeout;
    }

    private void ApplyFont()
    {
        if (readOnly || selected?.Font == null) return;
        string family = face.Text.Trim();
        if (family.Length is < 1 or > 128 || family.Any(c => char.IsControl(c) || char.IsSurrogate(c) || c is '\u2028' or '\u2029')
            || !double.TryParse(points.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out double size)
            || !(size >= 1 && size <= 255) || Math.Abs(size * 20 - Math.Round(size * 20)) > .000001)
        {
            description.Text = "Enter a font family and a size between 1 and 255 points in steps of 0.05.";
            return;
        }
        if (selected.WholePointFont && size != Math.Truncate(size))
        {
            description.Text = "This font record stores only whole point sizes.";
            return;
        }
        var obj = selected;
        var font = new TemplateFont { Family = family, Size = size, Bold = bold.IsChecked == true, Italic = italic.IsChecked == true,
            Underline = underline.IsChecked == true, Strikeout = strike.IsChecked == true };
        var previous = edits.Fonts.TryGetValue(obj.Id, out var change) ? change : obj.Font;
        if (previous.SameAs(font)) return;
        bool original = obj.Font.SameAs(font), dirty = IsDirty;
        if (!dirty && !original && !canEdit()) { Select(obj); return; }
        ClearGroupHistory();
        if (original) edits.Fonts.Remove(obj.Id); else edits.Fonts[obj.Id] = font;
        Render(current, obj);
        if (dirty != IsDirty) dirtyChanged(IsDirty);
    }
}
