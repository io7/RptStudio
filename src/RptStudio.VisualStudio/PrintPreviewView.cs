using System.Collections.Generic;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace RptStudio.VisualStudio;

internal sealed partial class PrintPreviewView : DockPanel
{
    private readonly Func<string, Dictionary<string, PrintInterval[]>, Task<PrintSnapshot>> render;
    private readonly string reportPath;
    private readonly Button previous, next, save, back, apply, load;
    private readonly TextBox input = new() { Text = "[]", AcceptsReturn = true, MinLines = 2, MaxLines = 5,
        MaxLength = 8 * 1024 * 1024, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock position = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6) };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Image image = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    private readonly TextBox pageText = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox tables = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Expander tablePanel = new() { Header = "Report tables and links", Visibility = Visibility.Collapsed };
    private readonly ScrollViewer scroll;
    private byte[]? pdf;
    private int page, pages, revision;
    private bool busy;

    public PrintPreviewView(Func<string, Dictionary<string, PrintInterval[]>, Task<PrintSnapshot>> render, string reportPath, Action close)
    {
        this.render = render;
        this.reportPath = reportPath;
        Margin = new Thickness(8);
        var bar = new WrapPanel();
        back = AddButton(bar, "Return to design", "RptStudioPrintClose", close);
        previous = AddButton(bar, "Previous page", "RptStudioPrintPrevious", () => _ = ShowPageAsync(page - 1));
        bar.Children.Add(position);
        next = AddButton(bar, "Next page", "RptStudioPrintNext", () => _ = ShowPageAsync(page + 1));
        save = AddButton(bar, "Save PDF…", "RptStudioPrintSave", SavePdf);
        AtTop(bar);
        var data = new StackPanel { Margin = new Thickness(4) };
        data.Children.Add(new Label { Content = "JSON preview data", Target = input });
        AutomationProperties.SetAutomationId(input, "RptStudioPrintInput");
        data.Children.Add(input);
        var actions = new WrapPanel();
        load = AddButton(actions, "Open JSON…", "RptStudioPrintLoad", LoadJson);
        apply = AddButton(actions, "Apply data", "RptStudioPrintApply", () => _ = RenderAsync());
        data.Children.Add(actions);
        tablePanel.Content = tables;
        AutomationProperties.SetAutomationId(tablePanel, "RptStudioPrintTablesPanel");
        AutomationProperties.SetAutomationId(tables, "RptStudioPrintTables");
        AutomationProperties.SetName(tables, "Saved tables, columns and links");
        data.Children.Add(tablePanel);
        var expander = new Expander { Header = "Preview data", Content = data };
        AutomationProperties.SetAutomationId(expander, "RptStudioPrintData");
        AtTop(expander);
        AtTop(BuildRanges());
        AutomationProperties.SetAutomationId(position, "RptStudioPrintPosition");
        AutomationProperties.SetAutomationId(message, "RptStudioPrintMessage");
        AtTop(message);
        var text = new Expander { Header = "Page text", Content = pageText };
        AutomationProperties.SetAutomationId(text, "RptStudioPrintTextSection");
        AutomationProperties.SetAutomationId(pageText, "RptStudioPrintText");
        SetDock(text, Dock.Bottom); Children.Add(text);
        AutomationProperties.SetAutomationId(image, "RptStudioPrintedPage");
        scroll = new ScrollViewer { Content = image, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Children.Add(scroll);
        void AtTop(UIElement item) { SetDock(item, Dock.Top); Children.Add(item); }
    }

    private static Button AddButton(Panel bar, string label, string id, Action action)
    {
        var button = new Button { Content = label, Margin = new Thickness(2), Padding = new Thickness(6, 2, 6, 2) };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => action();
        bar.Children.Add(button);
        return button;
    }

    public void Open() { back.Focus(); _ = RenderAsync(); }
    public void Close() { revision++; pdf = null; }

    private async Task RenderAsync()
    {
        int version = ++revision;
        pdf = null; image.Source = null; pageText.Clear(); page = pages = 0;
        position.Text = "Preparing preview…"; message.Text = "";
        SetBusy(true);
        try
        {
            var result = await render(input.Text, EditedRanges());
            if (version != revision) return;
            ShowRanges(result.Ranges);
            tables.Text = result.TableGuide;
            tablePanel.Visibility = tables.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            pdf = Convert.FromBase64String(result.Pdf);
            message.Text = string.Join("\n", result.Warnings);
            await ShowPageAsync(1);
        }
        catch (Exception ex) { if (version == revision) { position.Text = ""; message.Text = ex.Message; } }
        finally { if (version == revision) SetBusy(false); }
    }

    private async Task ShowPageAsync(int number)
    {
        if (pdf == null) return;
        int version = revision;
        SetBusy(true);
        try
        {
            var result = await EngineClient.PrintPageAsync(pdf, number);
            if (version != revision) return;
            using var bytes = new MemoryStream(Convert.FromBase64String(result.Image));
            var bitmap = new BitmapImage();
            bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = bytes; bitmap.EndInit(); bitmap.Freeze();
            image.Source = bitmap; pageText.Text = result.Text;
            page = result.Number; pages = result.Count;
            position.Text = $"Page {page} of {pages}";
            AutomationProperties.SetName(image, position.Text);
            scroll.ScrollToTop();
        }
        catch (Exception ex) { if (version == revision) { position.Text = page == 0 ? "" : $"Page {page} of {pages}"; message.Text = ex.Message; } }
        finally { if (version == revision) SetBusy(false); }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        rangePanel.IsEnabled = !busy;
        previous.IsEnabled = !busy && page > 1;
        next.IsEnabled = !busy && page < pages;
        save.IsEnabled = !busy && page > 0;
        apply.IsEnabled = load.IsEnabled = !busy;
    }

    private void LoadJson()
    {
        var picker = new OpenFileDialog { Filter = "JSON data (*.json)|*.json", Title = "Open print preview data" };
        if (picker.ShowDialog() != true) return;
        try
        {
            using var stream = File.OpenRead(picker.FileName);
            if (stream.Length > 8 * 1024 * 1024) throw new IOException("Choose up to 8 MiB of preview data.");
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
            input.Text = reader.ReadToEnd();
            changedRanges.Clear();
            _ = RenderAsync();
        }
        catch (Exception ex) { message.Text = ex.Message; }
    }

    private void SavePdf()
    {
        if (pdf == null || busy) return;
        var picker = new SaveFileDialog { Filter = "PDF (*.pdf)|*.pdf", DefaultExt = ".pdf", Title = "Save printed PDF",
            InitialDirectory = Path.GetDirectoryName(reportPath), FileName = Path.GetFileNameWithoutExtension(reportPath) + ".pdf" };
        if (picker.ShowDialog() != true) return;
        try
        {
            if (!string.Equals(Path.GetExtension(picker.FileName), ".pdf", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a file with the .pdf extension.");
            EditorFile.Write(picker.FileName, pdf, null);
        }
        catch (Exception ex) { message.Text = ex.Message; }
    }
}
