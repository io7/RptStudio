using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly ToggleButton toolsToggle = new() { Content = "Report tools", Margin = new Thickness(3) };
    private readonly ScrollViewer reportTools = new() { Visibility = Visibility.Collapsed, Width = 330,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    internal event Action? PropertySelectionChanged;
    internal event Action? PropertiesRequested;
    private TemplateTextElement? SelectedTextElement => tree.SelectedItem is TreeViewItem { Tag: TemplateTextElement element } &&
        element.Owner == selected ? element : null;
    private string FormatCommand => SelectedTextElement is { } element ? (element.IsField ? "Format Embedded Field" : "Text Formatting") :
        selected?.FormatCommand ?? (selectedGroup != null ? "Format Group" : selectedSection != null ? "Section Expert" : "Format Object");
    private string FormatCaption => FormatCommand == "Format Object" ? FormatCommand : FormatCommand + "…";
    private readonly ContextMenu objectMenu = new();
    private readonly PlacementToolbar toolbar = new() { Margin = new Thickness(6, 4, 6, 0) };
    private readonly WrapPanel placementOptions = new() { Margin = new Thickness(4, 0, 4, 0) };
    private readonly RadioButton selectTool = new();
    private readonly RadioButton subreportTool = new();
    private readonly RadioButton chartTool = new();
    private readonly ComboBox subreportSource = new() { ItemsSource = new[] { "Existing report…", "New blank subreport" }, SelectedIndex = 0 };
    private readonly TextBox subreportName = new() { MinWidth = 105, MaxLength = 255, ToolTip = "Leave empty to use the placement name" };
    private readonly RadioButton fieldTool = new();
    private readonly ComboBox fieldPicker = new() { MinWidth = 155, MaxWidth = 290, IsTextSearchEnabled = true,
        Visibility = Visibility.Collapsed, ToolTip = "Choose a database or report field" };
    private readonly Action<TemplateInsertion> insertControl;
    private readonly Action<string> deleteControl;
    private readonly MenuItem deleteMenuItem = new() { Header = "_Delete" };
    private string? insertKind;
    private bool showingPreview;
    private (TemplateObject Object, TemplateBounds Bounds, CanvasMove Move, Point Start, TranslateTransform Transform)? drag;

    // Expose the focusable canvas surface to UI Automation and screen readers.
    private sealed class CanvasPaper : StackPanel
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new PaperPeer(this);

        private sealed class PaperPeer(CanvasPaper owner) : FrameworkElementAutomationPeer(owner)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
            protected override string GetClassNameCore() => "StackPanel";
        }
    }

    // Allow placement tools to wrap and stay keyboard-accessible in a narrow document window.
    private sealed class PlacementToolbar : WrapPanel
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new ToolbarPeer(this);

        private sealed class ToolbarPeer(PlacementToolbar owner) : FrameworkElementAutomationPeer(owner)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ToolBar;
            protected override string GetClassNameCore() => "ToolBar";
        }
    }

    private sealed class ControlFrame : Border
    {
        public ControlFrame(TemplateView view, TemplateObject obj) { View = view; Object = obj; }
        public TemplateView View { get; }
        public TemplateObject Object { get; }
        protected override AutomationPeer OnCreateAutomationPeer() => new FramePeer(this);
    }

    private sealed class FramePeer(ControlFrame frame) : FrameworkElementAutomationPeer(frame), ITransformProvider, IInvokeProvider
    {
        public override object GetPattern(PatternInterface pattern) =>
            pattern is PatternInterface.Transform or PatternInterface.Invoke ? this : base.GetPattern(pattern);
        public bool CanMove => frame.IsEnabled && !frame.View.readOnly && !frame.View.showingPreview && frame.Object.CanSetBounds;
        public bool CanResize => false;
        public bool CanRotate => false;
        public void Rotate(double degrees) => throw new InvalidOperationException();
        public void Resize(double width, double height) => throw new InvalidOperationException();
        public void Move(double x, double y)
        {
            if (!CanMove || double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) throw new InvalidOperationException();
            var point = ((Canvas)frame.Parent).PointFromScreen(new Point(x, y));
            var bounds = frame.View.Bounds(frame.Object);
            var move = frame.View.CreateMove(frame.Object, bounds);
            move.Track(point.X - bounds.Left / CanvasMove.TwipsPerDip, point.Y - bounds.Top / CanvasMove.TwipsPerDip, 0, 0);
            frame.View.CommitMove(frame.Object, bounds, move);
        }
        public void Invoke()
        {
            frame.View.visuals[frame.Object].Node.IsSelected = true;
            _ = frame.View.OpenObjectFormatAsync();
        }
    }

    private sealed class SectionCanvas(TemplateView view) : Canvas
    {
        public void Invoke()
        {
            int index = (int)Tag;
            if (view.insertKind != null) view.InsertAt(index, new Point());
            else
            {
                if (view.tree.SelectedItem is TreeViewItem previous) previous.IsSelected = false;
                view.Select(null, null, view.current.Sections[index]);
                _ = view.OpenObjectFormatAsync();
            }
        }
        protected override AutomationPeer OnCreateAutomationPeer() => new SectionPeer(this);
    }

    private sealed class SectionPeer(SectionCanvas section) : FrameworkElementAutomationPeer(section), IInvokeProvider
    {
        public override object GetPattern(PatternInterface pattern) => pattern == PatternInterface.Invoke ? this : base.GetPattern(pattern);
        // Placing a file opens a modal picker. Return the automation call before it opens.
        public void Invoke() => PlaceAsync().FileAndForget("RptStudio/PlaceControl");

        private async Task PlaceAsync()
        {
            await Task.Yield();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            section.Invoke();
        }
    }

    private void BuildToolbar()
    {
        AutomationProperties.SetName(toolbar, "Report controls");
        AutomationProperties.SetAutomationId(toolbar, "RptStudioControlsToolbar");
        KeyboardNavigation.SetDirectionalNavigation(toolbar, KeyboardNavigationMode.Cycle);
        var naming = new StackPanel { Orientation = Orientation.Horizontal };
        var nameLabel = new Label { Content = "_Name", Target = subreportName };
        naming.Children.Add(nameLabel);
        naming.Children.Add(subreportName);
        AutomationProperties.SetLabeledBy(subreportName, nameLabel);
        AutomationProperties.SetAutomationId(subreportName, "RptStudioSubreportName");
        AutomationProperties.SetName(subreportSource, "Subreport source");
        AutomationProperties.SetAutomationId(subreportSource, "RptStudioSubreportSource");
        void ShowSubreportOptions()
        {
            subreportSource.Visibility = insertKind == "Subreport" ? Visibility.Visible : Visibility.Collapsed;
            naming.Visibility = insertKind == "Subreport" && subreportSource.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        subreportSource.SelectionChanged += (_, _) => ShowSubreportOptions();
        foreach (var name in new[] { "Select", "Text", "Line", "Diagonal", "Box", "Field", "Picture", "Subreport", "Chart" })
        {
            var button = name switch { "Select" => selectTool, "Diagonal" => diagonalTool, "Field" => fieldTool,
                "Subreport" => subreportTool, "Chart" => chartTool, _ => new RadioButton() };
            button.SetResourceReference(StyleProperty, VsResourceKeys.ThemedDialogToggleButtonStyleKey);
            SetToolCaption(button, name == "Subreport" ? "S_ubreport" : "_" + name);
            button.Margin = new Thickness(0, 0, button == selectTool ? 10 : 4, 4);
            button.ToolTip = name == "Select" ? "Select or move an existing control" : "Place a new " + name.ToLowerInvariant() + " in a report section";
            AutomationProperties.SetAutomationId(button, "RptStudioTool" + name);
            button.Checked += (_, _) =>
            {
                newGroupForm.Visibility = Visibility.Collapsed;
                EndCanvasMove();
                insertKind = button == selectTool ? null : name;
                fieldPicker.Visibility = insertKind == "Field" ? Visibility.Visible : Visibility.Collapsed;
                ShowSubreportOptions();
                paper.Cursor = insertKind == null ? null : Cursors.Cross;
            };
            toolbar.Children.Add(button);
        }
        diagonalTool.ToolTip = "Draw from top left to bottom right, in one section or from a group header to its group footer. SAP’s designer may straighten this line.";
        AutomationProperties.SetName(fieldPicker, "Field source");
        AutomationProperties.SetAutomationId(fieldPicker, "RptStudioFieldPicker");
        placementOptions.Children.Add(fieldPicker);
        placementOptions.Children.Add(subreportSource);
        placementOptions.Children.Add(naming);
        selectTool.IsChecked = true;
    }

    // A new chart is four inches wide and two high: a bar chart that the Chart Expert edits.
    private const int ChartWidth = 5760, ChartHeight = 2880;
    internal const string ChartToolTip = "Place a bar chart in the report header or footer, then choose its type and fields in the Chart Expert";

    private static void SetToolCaption(ButtonBase button, string mnemonic)
    {
        button.Content = new AccessText { Text = mnemonic };
        button.Padding = new Thickness(8, 3, 8, 3);
        button.MinHeight = 26;
        AutomationProperties.SetName(button, mnemonic.Replace("_", ""));
    }

    private void PlaceControl(object sender, MouseButtonEventArgs e)
    {
        if (insertKind == null || sender is not Canvas band) return;
        e.Handled = true;
        if (insertKind == "Diagonal") StartDiagonal(band, e.GetPosition(band));
        else InsertAt((int)band.Tag, e.GetPosition(band));
    }

    private void InsertAt(int section, Point point, Vector? size = null, (int Section, int Bottom)? end = null)
    {
        if (insertKind is not string kind || readOnly || showingPreview || !current.Sections[section].CanInsert) return;
        bool diagonal = kind == "Diagonal";
        if (diagonal)
        {
            if (!Extended) return;
            kind = "Line";
        }
        var source = kind == "Field" ? fieldPicker.SelectedItem as TemplateFieldChoice : null;
        if (kind == "Field" && source == null) return;
        var names = new HashSet<string>(current.Sections.SelectMany(s => s.Objects).Select(o => o.Name), StringComparer.OrdinalIgnoreCase);
        bool pictureField = source?.Kind == "Database picture";
        string prefix = pictureField ? "DatabasePicture" : kind;
        int ordinal = 1;
        while (names.Contains(prefix + ordinal.ToString(CultureInfo.InvariantCulture))) ordinal++;
        bool drawing = kind is "Line" or "Box";
        int left = (int)Math.Max(0, Math.Min(short.MaxValue, Math.Round(point.X * CanvasMove.TwipsPerDip)));
        int top = (int)Math.Max(0, Math.Min(short.MaxValue, Math.Round(point.Y * CanvasMove.TwipsPerDip)));
        int width = kind == "Subreport" ? Math.Max(1, Math.Min(ushort.MaxValue, current.WidthTwips - left))
            : kind == "Chart" ? Math.Max(1, Math.Min(ChartWidth, current.WidthTwips - left))
            : kind == "Picture" ? 0 : drawing ? 720 : 1440;
        int height = kind == "Subreport" ? 600 : kind == "Chart" ? ChartHeight : kind == "Picture" ? 0 : pictureField ? 1440 : drawing ? (kind == "Line" ? 0 : 360) : 240;
        if (diagonal)
        {
            width = Math.Max(1, Math.Min(720, current.WidthTwips - left));
            height = Math.Max(1, Math.Min(360, current.Sections[section].HeightTwips - top));
            if (size is Vector delta)
            {
                width = (int)Math.Round(delta.X * CanvasMove.TwipsPerDip);
                height = (int)Math.Round(delta.Y * CanvasMove.TwipsPerDip);
                if (width <= 0 || height <= 0 || (top + height > current.Sections[section].HeightTwips && end == null))
                {
                    selectTool.IsChecked = true;
                    ShowError(width <= 0 || height <= 0 ? DownwardOnly : "End the diagonal in this section or in the footer of its group.");
                    return;
                }
                // SAP's form of a line into a later section: its width, no height, and the end there.
                if (top + height > current.Sections[section].HeightTwips) height = 0;
                else end = null;
            }
        }
        bool blank = kind == "Subreport" && subreportSource.SelectedIndex == 1;
        string? name = blank && !string.IsNullOrWhiteSpace(subreportName.Text) ? subreportName.Text.Trim() : null;
        int childCount = current.Subreports.Length;
        selectTool.IsChecked = true;
        insertControl(new TemplateInsertion { Scope = ((TemplateSubreport)documents.SelectedItem).Id, Section = section,
            Kind = kind, Binding = source?.Source, BindingKind = source?.Kind, Name = prefix + ordinal.ToString(CultureInfo.InvariantCulture),
            CreateSubreport = blank, ReportName = name, AllowDiagonalLines = diagonal,
            EndSection = diagonal ? end?.Section : null, EndBottomTwips = diagonal ? end?.Bottom : null,
            Bounds = new TemplateBounds { Left = left, Top = top, Width = width, Height = height } });
        if (blank && current.Subreports.Length > childCount) subreportName.Clear();
    }

    private void WireCanvasInput(Action<int, bool> editFormula)
    {
        var item = new MenuItem();
        AutomationProperties.SetAutomationId(item, "RptStudioObjectFormat");
        item.Click += (_, _) => _ = OpenObjectFormatAsync();
        objectMenu.Items.Add(item);
        var chartExpert = new MenuItem { Header = "_Chart Expert…" };
        AutomationProperties.SetAutomationId(chartExpert, "RptStudioChartExpert");
        chartExpert.Click += (_, _) => _ = OpenObjectFormatAsync(FormatAction.ChartExpert);
        objectMenu.Items.Add(chartExpert);
        var crossTabExpert = new MenuItem { Header = "_Cross-Tab Expert…" };
        AutomationProperties.SetAutomationId(crossTabExpert, "RptStudioCrossTabExpert");
        crossTabExpert.Click += (_, _) => _ = OpenObjectFormatAsync(FormatAction.CrossTabExpert);
        objectMenu.Items.Add(crossTabExpert);
        var editSubreport = new MenuItem { Header = "_Edit Subreport" };
        AutomationProperties.SetAutomationId(editSubreport, "RptStudioEditSubreport");
        editSubreport.Click += (_, _) => OpenSelectedSubreport();
        objectMenu.Items.Insert(0, editSubreport);
        var subreportLinks = new MenuItem { Header = "_Change Subreport Links…" };
        AutomationProperties.SetAutomationId(subreportLinks, "RptStudioChangeSubreportLinks");
        subreportLinks.Click += (_, _) => OpenSubreportLinks();
        objectMenu.Items.Add(subreportLinks);
        var formula = new MenuItem { Header = "_Edit Formula…" };
        AutomationProperties.SetAutomationId(formula, "RptStudioEditFormula");
        formula.Click += (_, _) =>
        {
            if (!readOnly && !showingPreview && selected?.FormulaOrdinal is int ordinal)
                editFormula(ordinal, objectMenu.PlacementTarget is TreeViewItem);
        };
        objectMenu.Items.Insert(0, formula);
        var editText = new MenuItem { Header = "_Edit Text Object" };
        AutomationProperties.SetAutomationId(editText, "RptStudioEditTextObject");
        // Crystal Reports edits the caption in place on the canvas. Format Object keeps the dialog.
        editText.Click += (_, _) => BeginTextEdit();
        objectMenu.Items.Insert(0, editText);
        var formatText = new MenuItem();
        AutomationProperties.SetAutomationId(formatText, "RptStudioEditFormattedText");
        formatText.Click += (_, _) => _ = OpenTextObjectAsync();
        objectMenu.Items.Insert(1, formatText);
        var showProperties = new MenuItem { Header = "_Properties", InputGestureText = "F4" };
        AutomationProperties.SetAutomationId(showProperties, "RptStudioObjectProperties");
        showProperties.Click += (_, _) => PropertiesRequested?.Invoke();
        objectMenu.Items.Add(showProperties);
        var reportMenu = new MenuItem { Header = "_Report" };
        AutomationProperties.SetAutomationId(reportMenu, "RptStudioReportMenu");
        var printClock = new MenuItem { Header = "Set Print _Date and Time…" };
        AutomationProperties.SetAutomationId(printClock, "RptStudioSetPrintDateAndTime");
        printClock.Click += (_, _) => OpenPrintDateAndTime();
        reportMenu.Items.Add(printClock);
        var parameterFields = new MenuItem { Header = "Parameter _Fields…" };
        AutomationProperties.SetAutomationId(parameterFields, "RptStudioParameterFieldsMenu");
        parameterFields.Click += (_, _) => OpenParameterFields();
        reportMenu.Items.Add(parameterFields);
        var runningTotal = new MenuItem { Header = "New Running _Total…" };
        AutomationProperties.SetAutomationId(runningTotal, "RptStudioNewRunningTotalMenu");
        runningTotal.Click += (_, _) => CreateRunningTotal();
        reportMenu.Items.Add(runningTotal);
        objectMenu.Items.Add(reportMenu);
        AutomationProperties.SetAutomationId(alignMenuItem, "RptStudioAlignWithObject");
        alignMenuItem.Click += (_, _) => OpenAlignment();
        objectMenu.Items.Add(alignMenuItem);
        AutomationProperties.SetAutomationId(deleteMenuItem, "RptStudioObjectDelete");
        deleteMenuItem.Click += (_, _) => DeleteSelectedControl();
        objectMenu.Items.Add(deleteMenuItem);
        objectMenu.Opened += (_, _) =>
        {
            if (objectMenu.PlacementTarget is FrameworkElement { Tag: TemplateObject obj } && visuals.TryGetValue(obj, out var entry))
            {
                entry.Node.IsSelected = true;
                Select(obj);
            }
            else if (objectMenu.PlacementTarget is TreeViewItem node) node.IsSelected = true;
            else if (objectMenu.PlacementTarget is FrameworkElement { Tag: int section } && (uint)section < current.Sections.Length)
            {
                if (tree.SelectedItem is TreeViewItem previous) previous.IsSelected = false;
                Select(null, null, current.Sections[section]);
            }
            item.Header = "_" + FormatCaption;
            bool reportCommands = documents.Items.Count > 0 && !showingPreview;
            printClock.Visibility = reportCommands && RootLayout.PrintDateAndTime != null ? Visibility.Visible : Visibility.Collapsed;
            parameterFields.Visibility = reportCommands && current.ParameterDefinitions != null ? Visibility.Visible : Visibility.Collapsed;
            runningTotal.Visibility = reportCommands && !readOnly && current.RunningTotalOptions != null ? Visibility.Visible : Visibility.Collapsed;
            reportMenu.Visibility = printClock.Visibility == Visibility.Visible || parameterFields.Visibility == Visibility.Visible || runningTotal.Visibility == Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
            subreportLinks.Visibility = editSubreport.Visibility = selected?.SubreportId != null ? Visibility.Visible : Visibility.Collapsed;
            crossTabExpert.Visibility = selected?.CrossTab != null ? Visibility.Visible : Visibility.Collapsed;
            chartExpert.Visibility = selected?.HasChartExpert == true ? Visibility.Visible : Visibility.Collapsed;
            editText.Visibility = !readOnly && !showingPreview && selected is { Editable: true, Kind: "Text" or "Field heading" }
                ? Visibility.Visible : Visibility.Collapsed;
            // A text with several styles or fields opens in the dialog. A caption can be typed in place, or styled there.
            formatText.Visibility = CanFormatText(selected) ? Visibility.Visible : Visibility.Collapsed;
            formatText.Header = editText.Visibility == Visibility.Visible ? "Edit Formatted _Text…" : "_Edit Text Object…";
            formula.Visibility = !readOnly && !showingPreview && selected?.FormulaOrdinal != null ? Visibility.Visible : Visibility.Collapsed;
            // A text element node in the outline belongs to its object; the command aligns the object.
            alignMenuItem.Visibility = CanAlign(selected) ? Visibility.Visible : Visibility.Collapsed;
            deleteMenuItem.IsEnabled = !readOnly && !showingPreview && selected is { CanDelete: true };
            deleteMenuItem.Visibility = selected is { CanDelete: true } ? Visibility.Visible : Visibility.Collapsed;
        };
        // The bands and frames take no keyboard focus, so a click on them would not end the edit.
        paper.PreviewMouseDown += (_, e) =>
        {
            // Neither does a click on an empty band or a fixed object take the focus from the sidebar
            // label. Move it here, so its caption change becomes one step and designer Undo is enabled.
            if (label.IsKeyboardFocusWithin)
            {
                SealCaptionSession();
                paper.Focus();
            }
            if (textEdit is not { } edit || IsWithin(e.OriginalSource as DependencyObject, edit.Editor)) return;
            bool focused = edit.Editor.IsKeyboardFocusWithin;
            EndTextEdit(TextEditEnd.Commit, false);
            if (focused) paper.Focus();
        };
        paper.MouseMove += (_, e) =>
        {
            if (drawingLine is { } drawing)
            {
                var at = e.GetPosition(drawing.Band);
                drawing.Guide.X2 = at.X;
                drawing.Guide.Y2 = at.Y;
            }
            else TrackCanvasMove(e.GetPosition(paper));
        };
        paper.MouseLeftButtonUp += (_, e) =>
        {
            if (drawingLine is { } drawing)
            {
                var delta = e.GetPosition(drawing.Band) - drawing.Start;
                var end = LaterBandAt((int)drawing.Band.Tag, e.GetPosition(paper));
                EndCanvasMove();
                bool click = Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance;
                InsertAt((int)drawing.Band.Tag, drawing.Start, click ? null : delta, end);
                e.Handled = true;
                return;
            }
            if (drag is not { } active) return;
            TrackCanvasMove(e.GetPosition(paper));
            EndCanvasMove();
            if (active.Move.Started) CommitMove(active.Object, active.Bounds, active.Move);
            e.Handled = true;
        };
        paper.LostMouseCapture += (_, _) => { if (!paper.IsMouseCaptured) EndCanvasMove(); };
        Unloaded += (_, _) => EndCanvasMove();
        PreviewKeyDown += (_, e) =>
        {
            if (fieldPicker.IsDropDownOpen || subreportSource.IsDropDownOpen || compatibility.IsDropDownOpen) return;
            if (e.Key == Key.Escape && (drag != null || insertKind != null))
            {
                EndCanvasMove();
                selectTool.IsChecked = true;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && insertKind != null &&
                (tree.IsKeyboardFocusWithin || toolbar.IsKeyboardFocusWithin || placementOptions.IsKeyboardFocusWithin || paper.IsKeyboardFocused))
            {
                var node = tree.SelectedItem as TreeViewItem;
                while (node?.Tag is TemplateObject) node = ItemsControl.ItemsControlFromItemContainer(node) as TreeViewItem;
                int section = node?.Tag switch { int index => index, TemplateGroup group => group.HeaderSection, _ => -1 };
                if (section >= 0) { InsertAt(section, new Point()); e.Handled = true; }
            }
            else if (e.Key == Key.Delete && insertKind == null && (tree.IsKeyboardFocusWithin || paper.IsKeyboardFocused) &&
                !readOnly && !showingPreview && selected is { CanDelete: true })
            {
                DeleteSelectedControl();
                e.Handled = true;
            }
            else if (insertKind == null && drag == null && drawingLine == null && textEdit == null &&
                paper.IsKeyboardFocused && !readOnly && !showingPreview && selected is { CanSetBounds: true } movable &&
                (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == ModifierKeys.None &&
                TryNudgeDirection(e.Key, out int dx, out int dy))
            {
                if (!e.IsRepeat || movable.Kind != "Line" || !movable.IsDiagonal)
                    NudgeSelectedControl(movable, dx, dy, (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
                e.Handled = true;
            }
        };
    }

    private static bool TryNudgeDirection(Key key, out int dx, out int dy)
    {
        (dx, dy) = key switch
        {
            Key.Left => (-1, 0),
            Key.Right => (1, 0),
            Key.Up => (0, -1),
            Key.Down => (0, 1),
            _ => (0, 0)
        };
        return dx != 0 || dy != 0;
    }

    private void NudgeSelectedControl(TemplateObject obj, int dx, int dy, bool large)
    {
        if (!visuals.ContainsKey(obj)) return;
        var bounds = Bounds(obj);
        var move = CreateMove(obj, bounds);
        move.Nudge(dx, dy, large);
        if (move.Left == bounds.Left && move.Top == bounds.Top) return;
        CommitMove(obj, bounds, move);
        paper.Focus();
    }

    private void DeleteSelectedControl()
    {
        if (readOnly || showingPreview || selected is not { CanDelete: true } obj) return;
        EndCanvasMove();
        deleteControl(obj.Id);
    }

    private void WireObject(FrameworkElement element, TemplateObject obj)
    {
        element.Tag = obj;
        element.ContextMenu = objectMenu;
        element.MouseLeftButtonDown += BeginCanvasMove;
    }

    private void BeginCanvasMove(object sender, MouseButtonEventArgs e)
    {
        var obj = (TemplateObject)((FrameworkElement)sender).Tag;
        // A click inside the caption editor places the caret. It does not move the control.
        if (textEdit is { } edit && IsWithin(e.OriginalSource as DependencyObject, edit.Editor)) return;
        var visual = visuals[obj];
        visual.Node.IsSelected = true;
        visual.Node.BringIntoView();
        e.Handled = true;
        if (readOnly || showingPreview || !obj.CanSetBounds) return;
        EndCanvasMove();
        paper.Focus();
        if (!paper.CaptureMouse()) return;
        var bounds = Bounds(obj);
        var move = CreateMove(obj, bounds);
        drag = (obj, bounds, move, e.GetPosition(paper), (TranslateTransform)visual.Frame.RenderTransform);
    }

    private CanvasMove CreateMove(TemplateObject obj, TemplateBounds bounds) => new(bounds.Left, bounds.Top, bounds.Width,
        bounds.Height, paper.Width, ((Canvas)visuals[obj].Frame.Parent).Height, obj.VerticalBoundsReadOnly, obj.Endpoint?.At(obj, bounds));

    private void CommitMove(TemplateObject obj, TemplateBounds bounds, CanvasMove move) =>
        SetBounds(obj, new TemplateBounds { Left = move.Left, Top = move.Top, Width = bounds.Width, Height = bounds.Height });

    private void TrackCanvasMove(Point position)
    {
        if (drag is not { } active) return;
        var delta = position - active.Start;
        active.Move.Track(delta.X, delta.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);
        if (!active.Move.Started) return;
        active.Transform.X = (active.Move.Left - active.Bounds.Left) / CanvasMove.TwipsPerDip;
        active.Transform.Y = (active.Move.Top - active.Bounds.Top) / CanvasMove.TwipsPerDip;
        paper.Cursor = active.Object.VerticalBoundsReadOnly ? Cursors.SizeWE : Cursors.SizeAll;
    }

    private (Canvas Band, Point Start, System.Windows.Shapes.Line Guide)? drawingLine;

    private void StartDiagonal(Canvas band, Point start)
    {
        if (!Extended || readOnly || showingPreview || !current.Sections[(int)band.Tag].CanInsert) return;
        EndCanvasMove();
        paper.Focus();
        if (!paper.CaptureMouse()) return;
        var guide = new System.Windows.Shapes.Line { X1 = start.X, Y1 = start.Y, X2 = start.X, Y2 = start.Y,
            IsHitTestVisible = false, StrokeThickness = 2, Stroke = Brushes.RoyalBlue };
        band.Children.Add(guide);
        drawingLine = (band, start, guide);
    }

    // The later section under the pointer, and the end's distance from its top in twips.
    // The later section level with the pointer, also when the pointer lies beside the paper.
    private (int Section, int Bottom)? LaterBandAt(int start, Point onPaper)
    {
        foreach (var band in paper.Children.OfType<SectionCanvas>())
        {
            if (band is not { Tag: int section, IsVisible: true } || section <= start || section >= current.Sections.Length) continue;
            double y = paper.TranslatePoint(onPaper, band).Y;
            if (y < 0 || y > band.ActualHeight) continue;
            return (section, (int)Math.Max(0, Math.Min(current.Sections[section].HeightTwips, Math.Round(y * CanvasMove.TwipsPerDip))));
        }
        return null;
    }

    private void EndCanvasMove()
    {
        if (drawingLine is { } drawing)
        {
            drawingLine = null;
            drawing.Band.Children.Remove(drawing.Guide);
            if (paper.IsMouseCaptured) paper.ReleaseMouseCapture();
        }
        if (drag is not { } active) return;
        drag = null;
        active.Transform.X = active.Transform.Y = 0;
        paper.Cursor = null;
        if (paper.IsMouseCaptured) paper.ReleaseMouseCapture();
    }
}
