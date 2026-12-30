using System.Collections.Generic;
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace RptStudio.VisualStudio;

internal delegate Task<PrintSnapshot> RenderPreview(string data, Dictionary<string, PrintInterval[]> ranges,
    string? sqlitePath, bool useSavedRows, SqlServerSelection? sqlServer, CancellationToken token);

internal sealed partial class PrintPreviewView : DockPanel
{
    private readonly RenderPreview render;
    private readonly TemplateLayout layout;
    private readonly string reportPath;
    private readonly Button previous, next, save, back, apply, load, saved, sqlite, server, cancel;
    private readonly TextBox input = new() { Text = "[]", AcceptsReturn = true, MinLines = 2, MaxLines = 5,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock position = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6) };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Image image = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    private readonly TextBox pageText = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox tables = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Expander tablePanel = new() { Header = "Report tables and links", Visibility = Visibility.Collapsed };
    private readonly ScrollViewer scroll;
    private readonly Expander dataPanel = new() { Header = "Preview data" };
    private byte[]? pdf;
    private int page, pages, revision;
    private bool busy;
    private CancellationTokenSource? refresh;
    private string? refreshError;
    private bool CanSave => !busy && page > 0 && pdf != null && refreshError == null;

    public PrintPreviewView(RenderPreview render, TemplateLayout layout, string reportPath, Action close)
    {
        this.render = render;
        this.layout = layout;
        this.reportPath = reportPath;
        Margin = new Thickness(8);
        var bar = new WrapPanel();
        back = AddButton(bar, "Return to design", "RptStudioPrintClose", close);
        previous = AddButton(bar, "Previous page", "RptStudioPrintPrevious", () => _ = ShowPageAsync(page - 1));
        bar.Children.Add(position);
        next = AddButton(bar, "Next page", "RptStudioPrintNext", () => _ = ShowPageAsync(page + 1));
        AddPrinting(bar);
        save = AddButton(bar, "Save PDF…", "RptStudioPrintSave", SavePdf);
        AtTop(bar);
        var data = new StackPanel { Margin = new Thickness(4) };
        data.Children.Add(new Label { Content = "JSON preview data", Target = input });
        AutomationProperties.SetAutomationId(input, "RptStudioPrintInput");
        data.Children.Add(input);
        var actions = new WrapPanel();
        load = AddButton(actions, "Open JSON…", "RptStudioPrintLoad", LoadJson);
        apply = AddButton(actions, "Apply data", "RptStudioPrintApply", () => _ = RenderAsync());
        saved = AddButton(actions, "Use saved rows", "RptStudioPrintSavedRows", () => _ = RenderAsync(useSavedRows: true));
        sqlite = AddButton(actions, "Refresh from SQLite…", "RptStudioPrintSqlite", ChooseSqlite);
        server = AddButton(actions, "Refresh from SQL Server…", "RptStudioPrintSqlServer", () => _ = RenderAsync(fromServer: true));
        cancel = AddButton(actions, "Cancel refresh", "RptStudioPrintCancel", CancelRefresh);
        cancel.Visibility = Visibility.Collapsed;
        data.Children.Add(actions);
        tablePanel.Content = tables;
        AutomationProperties.SetAutomationId(tablePanel, "RptStudioPrintTablesPanel");
        AutomationProperties.SetAutomationId(tables, "RptStudioPrintTables");
        AutomationProperties.SetName(tables, "Saved tables, columns and links");
        data.Children.Add(tablePanel);
        dataPanel.Content = data;
        AutomationProperties.SetAutomationId(dataPanel, "RptStudioPrintData");
        AtTop(dataPanel);
        AtTop(BuildRanges());
        AutomationProperties.SetAutomationId(position, "RptStudioPrintPosition");
        AutomationProperties.SetAutomationId(message, "RptStudioPrintMessage");
        AtTop(message);
        var text = new Expander { Header = "Page text", Content = pageText };
        AutomationProperties.SetAutomationId(text, "RptStudioPrintTextSection");
        AutomationProperties.SetAutomationId(pageText, "RptStudioPrintText");
        SetDock(text, Dock.Bottom); Children.Add(text);
        BuildTabs(); SetDock(tabBar, Dock.Bottom); Children.Add(tabBar);
        AutomationProperties.SetAutomationId(image, "RptStudioPrintedPage");
        paper.Children.Add(image);
        paper.Children.Add(linkLayer);
        var scaled = new Viewbox { Child = paper, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
        scroll = new ScrollViewer { Content = scaled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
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
    public void Close() { revision++; refresh?.Cancel(); pdf = null; }

    private async Task RenderAsync(string? sqlitePath = null, bool useSavedRows = false, bool fromServer = false,
        bool resetRanges = false)
    {
        int version = ++revision;
        refresh?.Cancel();
        using var operation = new CancellationTokenSource();
        refresh = operation;
        if (page == 0) position.Text = "Preparing preview…";
        cancel.Visibility = fromServer || sqlitePath != null || useSavedRows ? Visibility.Visible : Visibility.Collapsed;
        SetBusy(true);
        try
        {
            var source = fromServer ? TemplateView.ChooseSqlServer(layout, operation.Token) : null;
            if (fromServer && source == null) { CancelRefresh(); return; }
            // Try the defaults without discarding the displayed edits if the refresh fails.
            var ranges = resetRanges ? new Dictionary<string, PrintInterval[]>() : EditedRanges();
            // An on-demand child must use the same rows even if the user keeps typing.
            string data = input.Text;
            var result = await render(data, ranges, sqlitePath, useSavedRows, source, operation.Token);
            if (version != revision) return;
            byte[] candidate = Convert.FromBase64String(result.Pdf);
            var first = await EngineClient.PrintPageAsync(candidate, 1, operation.Token);
            if (version != revision) return;
            OpenMain(result, candidate, result.RefreshedData ?? data, useSavedRows);
            DisplayPage(first);
            if (result.RefreshedData != null) input.Text = result.RefreshedData;
            ShowRanges(result.Ranges);
            if (resetRanges) changedRanges.Clear();
            tables.Text = result.TableGuide;
            tablePanel.Visibility = tables.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            refreshError = null;
            ShowMessage(activeTab!.Message);
        }
        catch (Exception ex)
        {
            if (version != revision) return;
            RefreshFailed(ex.Message);
            if (page == 0)
            {
                position.Text = "";
                if (ex.Message.StartsWith("Missing parameter values.", StringComparison.Ordinal) && !dataPanel.IsExpanded)
                {
                    dataPanel.IsExpanded = true;
                    if (input.Text.Trim() == "[]") input.Text = "{\n  \"rows\": [],\n  \"parameters\": {}\n}";
                    input.Focus();
                }
            }
        }
        finally
        {
            if (ReferenceEquals(refresh, operation)) refresh = null;
            if (version == revision) { cancel.Visibility = Visibility.Collapsed; SetBusy(false); }
        }
    }

    private void ChooseSqlite()
    {
        var picker = new OpenFileDialog { Title = "Refresh from SQLite", Filter = "SQLite databases (*.sqlite;*.sqlite3;*.db)|*.sqlite;*.sqlite3;*.db",
            InitialDirectory = Path.GetDirectoryName(reportPath) };
        if (picker.ShowDialog() == true) _ = RenderAsync(picker.FileName);
    }

    private void CancelRefresh()
    {
        revision++;
        refresh?.Cancel();
        cancel.Visibility = Visibility.Collapsed;
        if (page == 0) position.Text = "";
        ShowMessage("Refresh cancelled.");
        SetBusy(false);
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
            DisplayPage(result);
        }
        catch (Exception ex) { if (version == revision) ShowMessage(ex.Message); }
        finally { if (version == revision) SetBusy(false); }
    }

    private void DisplayPage(PrintPage result)
    {
        using var bytes = new MemoryStream(Convert.FromBase64String(result.Image));
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = bytes; bitmap.EndInit(); bitmap.Freeze();
        image.Source = bitmap; pageText.Text = result.Text;
        paper.Width = bitmap.Width; paper.Height = bitmap.Height;
        if (activeTab != null) activeTab.Page = result.Number;
        ShowLinks(result.Number);
        page = result.Number; pages = result.Count;
        scroll.ScrollToTop();
    }

    private void ShowMessage(string note = "")
    {
        message.Text = refreshError == null ? note :
            $"Refresh failed. Refresh the main report before printing or saving a PDF.\n{refreshError}\n{note}".TrimEnd();
    }

    private void RefreshFailed(string error)
    {
        if (page > 0) refreshError = error;
        ShowMessage(page > 0 ? "" : error);
    }

    private void SetBusy(bool value)
    {
        busy = value;
        tabBar.IsEnabled = linkLayer.IsEnabled = !busy;
        rangePanel.IsEnabled = !busy;
        previous.IsEnabled = !busy && page > 1;
        next.IsEnabled = !busy && page < pages;
        save.IsEnabled = print.IsEnabled = size.IsEnabled = CanSave;
        back.IsEnabled = printing == null;
        stopPrinting.Visibility = printing == null ? Visibility.Collapsed : Visibility.Visible;
        if (page > 0)
        {
            var prefix = refreshError == null ? "" : "Previous preview · ";
            position.Text = $"{prefix}Page {page} of {pages}";
            AutomationProperties.SetName(image, position.Text);
        }
        apply.IsEnabled = load.IsEnabled = server.IsEnabled = sqlite.IsEnabled = saved.IsEnabled = !busy;
        input.IsReadOnly = cancel.Visibility == Visibility.Visible;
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
            _ = RenderAsync(resetRanges: true);
        }
        catch (Exception ex)
        {
            RefreshFailed(ex.Message);
            SetBusy(false);
        }
    }

    private void SavePdf()
    {
        if (!CanSave) return;
        var picker = new SaveFileDialog { Filter = "PDF (*.pdf)|*.pdf", DefaultExt = ".pdf", Title = "Save printed PDF",
            InitialDirectory = Path.GetDirectoryName(reportPath), FileName = Path.GetFileNameWithoutExtension(reportPath) + (activeTab?.Parent == null ? ".pdf" : "-subreport.pdf") };
        if (picker.ShowDialog() != true || !CanSave || pdf == null) return;
        try
        {
            if (!string.Equals(Path.GetExtension(picker.FileName), ".pdf", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a file with the .pdf extension.");
            EditorFile.Write(picker.FileName, pdf, null);
        }
        catch (Exception ex) { ShowMessage(ex.Message); }
    }
}
