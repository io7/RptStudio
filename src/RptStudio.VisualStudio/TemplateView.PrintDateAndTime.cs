using System;
using System.Globalization;
using System.Runtime.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class TemplatePrintDateAndTime
{
    [DataMember] public bool Current { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Date { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Time { get; set; }
}

internal sealed partial class TemplateView
{
    private readonly Func<TemplatePrintDateAndTime, bool> setPrintDateAndTime;

    private void OpenPrintDateAndTime()
    {
        if (RootLayout.PrintDateAndTime is not { } setting) return;
        CommitTextEdit();
        var revision = RootLayout.Revision;
        var readOnly = SelectionReadOnly;
        var window = FormatWindow(Window.GetWindow(this) ?? Application.Current.MainWindow, "Set Print Date and Time", "RptStudioPrintDateAndTime", 410, 270);
        var body = new DockPanel { Margin = new Thickness(16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = DialogButton(readOnly ? "Close" : "OK", "RptStudioPrintDateOK");
        ok.IsDefault = true;
        ok.IsCancel = readOnly;
        actions.Children.Add(ok);
        if (!readOnly) actions.Children.Add(DialogButton("Cancel", "RptStudioPrintDateCancel", true));
        DockPanel.SetDock(actions, Dock.Bottom);
        body.Children.Add(actions);
        var content = new StackPanel();
        body.Children.Add(content);
        var today = new RadioButton { Content = "_Today's Date and Time", IsChecked = setting.Current, IsEnabled = !readOnly };
        var other = new RadioButton { Content = "_Other", IsChecked = !setting.Current, IsEnabled = !readOnly, Margin = new Thickness(0, 8, 0, 3) };
        AutomationProperties.SetAutomationId(today, "RptStudioCurrentPrintDate");
        AutomationProperties.SetAutomationId(other, "RptStudioOtherPrintDate");
        content.Children.Add(today); content.Children.Add(other);
        var now = DateTime.Now;
        var firstDate = new DateTime(1601, 1, 1);
        var date = new DatePicker { DisplayDateStart = firstDate, MinWidth = 150,
            SelectedDateFormat = DatePickerFormat.Short,
            SelectedDate = setting.Current ? now.Date : DateTime.TryParseExact(setting.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var stored) ? stored : null };
        var time = new TextBox { MinWidth = 100, Text = setting.Current ? now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : setting.Time ?? "",
            VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetHelpText(time, "Enter hours, minutes and seconds as HH:mm:ss.");
        AutomationProperties.SetName(date, "Date"); AutomationProperties.SetName(time, "Time");
        AutomationProperties.SetAutomationId(date, "RptStudioPrintDate"); AutomationProperties.SetAutomationId(time, "RptStudioPrintTime");
        var fields = new Grid { Margin = new Thickness(18, 4, 0, 6), IsEnabled = !readOnly && !setting.Current };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void AddField(int row, string name, Control control)
        {
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new Label { Content = name, Target = control, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 3, 12, 3) };
            Grid.SetRow(label, row); fields.Children.Add(label);
            Grid.SetRow(control, row); Grid.SetColumn(control, 1); fields.Children.Add(control);
        }
        AddField(0, "_Date", date); AddField(1, "Ti_me", time);
        content.Children.Add(fields);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(status, "RptStudioPrintDateStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        UseDesignerTextColor(status); content.Children.Add(status);
        void ShowStatus(string message)
        {
            if (status.Text == message) return;
            status.Text = message;
            if (message.Length > 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        bool invalidDate = false;
        date.DateValidationError += (_, _) => { invalidDate = true; ShowStatus("Choose a print date."); };
        date.SelectedDateChanged += (_, _) => { invalidDate = false; ShowStatus(""); };
        today.Checked += (_, _) => fields.IsEnabled = false;
        other.Checked += (_, _) => fields.IsEnabled = !readOnly;
        ok.Click += (_, _) =>
        {
            if (readOnly) { window.Close(); return; }
            if (RootLayout.Revision != revision) { ShowStatus("The report changed. Reopen Set Print Date and Time."); return; }
            var value = new TemplatePrintDateAndTime { Current = today.IsChecked == true };
            if (!value.Current)
            {
                // Moving focus commits typed text through WPF's own regional calendar and validation.
                // Calendar selections, including two-digit years, keep their original DateTime.
                if (date.IsKeyboardFocusWithin) ok.Focus();
                if (invalidDate || date.SelectedDate is not DateTime selected)
                { invalidDate = false; ShowStatus("Choose a print date."); date.Focus(); return; }
                if (selected < firstDate)
                { ShowStatus("Choose a date in 1601 or later."); date.Focus(); return; }
                if (!TimeSpan.TryParseExact(time.Text.Trim(), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var clock))
                { ShowStatus("Enter a time as HH:mm:ss."); time.Focus(); return; }
                value.Date = selected.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                value.Time = clock.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            }
            if ((value.Current == setting.Current && value.Date == setting.Date && value.Time == setting.Time) || setPrintDateAndTime(value))
                window.DialogResult = true;
            else ShowStatus("The report could not be changed. Check write access and try again.");
        };
        window.Content = body;
        window.ContentRendered += (_, _) => { if (readOnly) ok.Focus(); else (setting.Current ? today : other).Focus(); };
        window.ShowDialog();
    }
}
