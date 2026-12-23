using System;
using System.ComponentModel;
using System.Drawing.Printing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace RptStudio.VisualStudio;

// Print… opens the Windows print dialog. The report engine then prints the previewed PDF and follows the job in the queue.
internal sealed partial class PrintPreviewView
{
    private const string NothingPrinted = " Nothing was printed. You can choose Save PDF… and print the file from another program or computer.";
    private readonly ComboBox size = new() { Margin = new Thickness(2), VerticalContentAlignment = VerticalAlignment.Center,
        ToolTip = "Actual size prints at 100 percent on the report's paper. Fit to page scales every page to the printer's paper." };
    private Button print = null!, stopPrinting = null!;
    private CancellationTokenSource? printing;

    private void AddPrinting(Panel bar)
    {
        print = AddButton(bar, "Print…", "RptStudioPrintSend", () => _ = PrintAsync());
        // The Windows dialog has no choice of size.
        size.Items.Add("Actual size");
        size.Items.Add("Fit to page");
        size.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(size, "RptStudioPrintSize");
        AutomationProperties.SetName(size, "Printed size");
        bar.Children.Add(size);
        stopPrinting = AddButton(bar, "Cancel printing", "RptStudioPrintStop", () =>
        {
            stopPrinting.IsEnabled = false;
            ShowMessage("Cancelling the print job…");
            printing?.Cancel();
        });
        stopPrinting.Visibility = Visibility.Collapsed;
    }

    private async Task PrintAsync()
    {
        if (!CanSave || pdf == null) return;
        byte[] snapshot = pdf;
        PrintJobRequest? job;
        try
        {
            if (PrinterSettings.InstalledPrinters.Count == 0)
            {
                ShowMessage("No printer is set up on this computer." + NothingPrinted);
                save.Focus();
                return;
            }
            job = ChoosePrinter();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidPrinterException)
        {
            ShowMessage($"The Windows print dialog could not open: {ex.Message}{NothingPrinted}");
            save.Focus();
            return;
        }
        if (job == null || !CanSave)
        {
            ShowMessage("Printing was cancelled. Nothing was sent to the printer.");
            return;
        }
        using var operation = new CancellationTokenSource();
        printing = operation;
        SetBusy(true);
        stopPrinting.IsEnabled = true;
        stopPrinting.Focus();
        ShowMessage($"Printing on {job.Printer}…");
        // A printer such as Microsoft Print to PDF asks for a file name. That window belongs to the engine and must come to the front.
        AllowSetForegroundWindow(-1);
        string note;
        bool failed = true;
        try
        {
            var outcome = await EngineClient.PrintJobAsync(snapshot, job, operation.Token);
            note = outcome.Message;
            failed = outcome.State == "problem";
        }
        catch (Exception ex) { note = ex.Message; }
        printing = null;
        SetBusy(false);
        ShowMessage(note);
        // A failure in a report that the user has left must not go unseen.
        if (failed && !IsVisible) MessageBox.Show(note, "RptStudio", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (IsVisible) (failed ? save : print).Focus();
    }

    private PrintJobRequest? ChoosePrinter()
    {
        using var dialog = new Forms.PrintDialog { UseEXDialog = true, AllowSomePages = pages > 1, AllowCurrentPage = pages > 1, AllowPrintToFile = false };
        var settings = dialog.PrinterSettings;
        settings.MinimumPage = settings.FromPage = 1;
        settings.MaximumPage = settings.ToPage = pages;
        settings.Collate = true;
        settings.DefaultPageSettings.Landscape = paper.Width > paper.Height;
        var owner = new Owner(new WindowInteropHelper(Window.GetWindow(this) ?? Application.Current.MainWindow).Handle);
        if (dialog.ShowDialog(owner) != Forms.DialogResult.OK) return null;
        settings = dialog.PrinterSettings;
        return new PrintJobRequest
        {
            Printer = settings.PrinterName,
            Title = Path.GetFileNameWithoutExtension(reportPath),
            Pages = settings.PrintRange switch
            {
                PrintRange.SomePages => FormattableString.Invariant($"{settings.FromPage}-{settings.ToPage}"),
                PrintRange.CurrentPage => FormattableString.Invariant($"{page}"),
                _ => null
            },
            Copies = settings.Copies,
            Collate = settings.Collate,
            FitToPage = size.SelectedIndex == 1,
            Settings = Convert.ToBase64String(DeviceMode(settings))
        };
    }

    private sealed class Owner(IntPtr handle) : Forms.IWin32Window
    {
        public IntPtr Handle { get; } = handle;
    }

    // Tray, two-sided printing and quality from the dialog. The engine sets paper, orientation and copies itself.
    private static byte[] DeviceMode(PrinterSettings settings)
    {
        IntPtr handle = settings.GetHdevmode();
        try
        {
            var mode = new byte[(int)GlobalSize(handle)];
            IntPtr source = GlobalLock(handle);
            try { Marshal.Copy(source, mode, 0, mode.Length); }
            finally { GlobalUnlock(handle); }
            return mode;
        }
        finally { GlobalFree(handle); }
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int process);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
}
