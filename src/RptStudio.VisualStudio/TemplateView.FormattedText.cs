using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Item = RptStudio.VisualStudio.TextObjectDraft.Item;
using Range = RptStudio.VisualStudio.TextObjectDraft.Range;
using Style = RptStudio.VisualStudio.TextObjectDraft.Style;

namespace RptStudio.VisualStudio;

// Edit Text Object as a dialog, for text with several styles or with embedded fields. It has the layout
// and the names of the dialog in VS Code. A caption in one style is still typed in place on the canvas.
internal sealed partial class TemplateView
{
    private readonly Func<TemplateTextTarget, Task<TemplateTextEditor>> inspectText;
    private readonly Func<TemplateTextContent, string?> setTextContent;
    private readonly Button openText = new() { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
    private bool openingText;

    private bool CanFormatText(TemplateObject? obj) => obj is { CanFormatText: true, FormatIndex: not null } && !SelectionReadOnly;

    private void BuildTextObjectButton(Panel inspector)
    {
        AutomationProperties.SetAutomationId(openText, "RptStudioOpenTextObject");
        openText.Click += (_, _) => _ = OpenTextObjectAsync();
        inspector.Children.Add(openText);
    }

    private void ShowTextObjectButton(TemplateObject? obj)
    {
        openText.Visibility = CanFormatText(obj) ? Visibility.Visible : Visibility.Collapsed;
        openText.Content = obj?.Editable == true ? "Edit Formatted Text…" : "Edit Text Object…";
    }

    private async Task OpenTextObjectAsync()
    {
        if (openingText || !CanFormatText(selected)) return;
        CommitTextEdit();
        if (selected is not { FormatIndex: int index } obj) return;
        openingText = true;
        string? revision = RootLayout.Revision;
        // Captions and other edits that wait for the next save do not change the revision.
        byte[] waiting = EngineJson.Serialize(edits);
        bool Changed() => RootLayout.Revision != revision || !waiting.SequenceEqual(EngineJson.Serialize(edits));
        var target = new TemplateTextTarget { Scope = Selection.Scope, Index = index };
        try
        {
            var model = await inspectText(target);
            if (Changed() || !ReferenceEquals(selected, obj) || target.Scope != Selection.Scope || !CanFormatText(obj)) return;
            var dialog = new TextObjectDialog(Window.GetWindow(this) ?? Application.Current.MainWindow, model, paragraphs => Changed()
                ? "The report changed. Reopen Edit Text Object."
                : setTextContent(new TemplateTextContent { Scope = target.Scope, Index = index, Paragraphs = paragraphs }));
            if (dialog.Show()) FocusOutline();
        }
        catch (Exception e) when (!ErrorHandler.IsCriticalException(e)) { ShowError(e.Message); }
        finally { openingText = false; }
    }

    private sealed class TextObjectDialog
    {
        private const string ClipboardFormat = "RptStudio.TextObject";
        private static readonly (string Kind, string Caption)[] FieldGroups =
            [("Database", "Database Fields"), ("Formula", "Formula Fields"), ("Group name", "Group Name Fields"), ("Special", "Special Fields")];

        private readonly Window window;
        private readonly TextObjectDraft draft;
        private readonly TemplateTextEditor model;
        private readonly TemplateTextParagraph[] original;
        private readonly Func<TemplateTextParagraph[], string?> apply;
        private readonly ComboBox family = new() { IsEditable = true, MinWidth = 150, MaxDropDownHeight = 250 };
        private readonly TextBox size = new() { Width = 52, VerticalContentAlignment = VerticalAlignment.Center };
        private readonly ToggleButton bold, italic, underline;
        private readonly TextBox color = new() { Width = 74, MaxLength = 7, VerticalContentAlignment = VerticalAlignment.Center };
        private readonly Button swatch = new() { Width = 26 };
        private readonly ComboBox field = new() { MinWidth = 200, MaxDropDownHeight = 300 };
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        // A white page as on the canvas, because the colors belong to the print.
        private readonly RichTextBox page = new() { AcceptsReturn = true, AcceptsTab = false, IsUndoEnabled = false, AllowDrop = false, Background = Brushes.White,
            Foreground = Brushes.Black, CaretBrush = Brushes.Black, Padding = new Thickness(4), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsInactiveSelectionHighlightEnabled = true };
        private Range selection;
        private Style? pending;
        private bool rendering, refreshing, composing;
        // Where the input method started to write.
        private int composed = int.MaxValue;
        // Shows the text in its style once an input method is done with the box.
        private readonly DispatcherTimer written = new(DispatcherPriority.Input) { Interval = TimeSpan.Zero };

        internal TextObjectDialog(Window? owner, TemplateTextEditor model, Func<TemplateTextParagraph[], string?> apply)
        {
            (this.model, this.apply) = (model, apply);
            draft = new TextObjectDraft(model.Paragraphs);
            page.Document.PagePadding = new Thickness(0);
            original = draft.Paragraphs();
            selection = new Range(1, draft.End);
            window = FormatWindow(owner, "Edit Text Object — " + model.Name, "RptStudioTextObject", 700, 460);

            var shell = new DockPanel { Margin = new Thickness(14) };
            var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            // Enter starts a new line in the text, so OK is not the default button. Ctrl+Enter applies the text.
            var ok = DialogButton("OK", "RptStudioTextObjectOK");
            ok.Click += (_, _) => Save();
            buttons.Children.Add(ok);
            buttons.Children.Add(DialogButton("Cancel", "RptStudioTextObjectCancel", true));
            DockPanel.SetDock(buttons, Dock.Right);
            footer.Children.Add(buttons);
            UseDesignerTextColor(status);
            AutomationProperties.SetAutomationId(status, "RptStudioTextObjectStatus");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Assertive);
            footer.Children.Add(status);
            DockPanel.SetDock(footer, Dock.Bottom);
            shell.Children.Add(footer);

            var tools = new WrapPanel();
            void Add(string text, Control control, string id)
            {
                var caption = new Label { Content = text, Target = control, Padding = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
                UseDesignerTextColor(caption);
                AutomationProperties.SetName(control, text.Replace("_", ""));
                AutomationProperties.SetAutomationId(control, id);
                var pair = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 8) };
                pair.Children.Add(caption); pair.Children.Add(control);
                tools.Children.Add(pair);
            }
            ToggleButton Toggle(string letter, string name, Func<Style, bool> read, Func<Style, bool, Style> write)
            {
                var button = new ToggleButton { Content = letter, MinWidth = 28, Margin = new Thickness(0, 0, 4, 8), ToolTip = name + " (Ctrl+" + letter + ")", Focusable = true };
                AutomationProperties.SetName(button, name);
                AutomationProperties.SetAutomationId(button, "RptStudioText" + name);
                // Screen readers switch the button without a click.
                void Flip(object sender, RoutedEventArgs e) { if (!refreshing) FlipStyle(read, write); }
                button.Checked += Flip;
                button.Unchecked += Flip;
                button.Click += (_, _) => page.Focus();
                tools.Children.Add(button);
                return button;
            }
            family.ItemsSource = InstalledFonts.Keys.Concat(model.Paragraphs.SelectMany(p => p.Runs).Select(r => r.Font.Family))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToArray();
            Add("_Font", family, "RptStudioTextFont");
            Add("_Size", size, "RptStudioTextSize");
            bold = Toggle("B", "Bold", s => s.Font.Bold, (s, on) => s.With(bold: on));
            bold.FontWeight = FontWeights.Bold;
            italic = Toggle("I", "Italic", s => s.Font.Italic, (s, on) => s.With(italic: on));
            italic.FontStyle = FontStyles.Italic;
            underline = Toggle("U", "Underline", s => s.Font.Underline, (s, on) => s.With(underline: on));
            underline.Content = new TextBlock { Text = "U", TextDecorations = TextDecorations.Underline };
            Add("_Color", color, "RptStudioTextColor");
            color.ToolTip = "#RRGGBB";
            swatch.Margin = new Thickness(-6, 0, 0, 8);
            AutomationProperties.SetName(swatch, "Choose color");
            AutomationProperties.SetAutomationId(swatch, "RptStudioTextChooseColor");
            swatch.Click += (_, _) => ChooseColor();
            tools.Children.Add(swatch);
            family.LostKeyboardFocus += (_, _) => SetFamily();
            family.DropDownClosed += (_, _) => SetFamily();
            size.LostKeyboardFocus += (_, _) => SetSize();
            color.LostKeyboardFocus += (_, _) => SetColor();
            foreach (Control control in new Control[] { family, size, color })
                control.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
                    e.Handled = true;
                    // Leaving the control applies its value.
                    if (control == family ? SetFamily() : control == size ? SetSize() : SetColor()) page.Focus();
                };
            DockPanel.SetDock(tools, Dock.Top);
            shell.Children.Add(tools);

            var insertion = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var insert = DialogButton("Insert F_ield", "RptStudioTextInsertField");
            insert.Click += (_, _) => InsertField();
            DockPanel.SetDock(insert, Dock.Right);
            insertion.Children.Add(insert);
            foreach (var (kind, caption) in FieldGroups)
            {
                var choices = model.Fields.Where(f => f.Kind == kind).ToArray();
                if (choices.Length == 0) continue;
                field.Items.Add(new ComboBoxItem { Content = caption, IsEnabled = false, FontWeight = FontWeights.SemiBold });
                foreach (var choice in choices) field.Items.Add(new ComboBoxItem { Content = choice.Source, Tag = choice, Padding = new Thickness(16, 2, 4, 2) });
            }
            field.SelectedItem = field.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Tag != null);
            field.IsEnabled = insert.IsEnabled = field.SelectedItem != null;
            AutomationProperties.SetName(field, "Field to insert");
            AutomationProperties.SetAutomationId(field, "RptStudioTextField");
            insertion.Children.Add(field);
            DockPanel.SetDock(insertion, Dock.Top);
            shell.Children.Add(insertion);

            const string help = "Enter adds a line. Ctrl+Enter applies the text. Escape cancels.";
            var hint = new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
            UseDesignerTextColor(hint);
            DockPanel.SetDock(hint, Dock.Bottom);
            shell.Children.Add(hint);
            AutomationProperties.SetName(page, "Text of " + model.Name);
            AutomationProperties.SetHelpText(page, help);
            AutomationProperties.SetAutomationId(page, "RptStudioTextPage");
            shell.Children.Add(page);

            TextCompositionManager.AddPreviewTextInputStartHandler(page, (_, e) =>
            {
                composing = e.TextComposition is FrameworkTextComposition;
                if (composing) composed = selection.Start;
            });
            written.Tick += (_, _) =>
            {
                written.Stop();
                if (composing) return;
                composed = int.MaxValue;
                if (window.IsVisible) Render();
            };
            page.PreviewTextInput += (_, e) =>
            {
                // An input method writes in the box itself; see TakeNativeText.
                if (e.TextComposition is FrameworkTextComposition)
                {
                    composing = false;
                    written.Start();
                    return;
                }
                if (e.Text.Length == 0 || e.Text.All(char.IsControl)) return;
                e.Handled = true;
                Type(e.Text);
            };
            page.PreviewKeyDown += OnKey;
            page.SelectionChanged += (_, _) => ReadSelection();
            // A refused value gives way to the style of the text.
            page.GotKeyboardFocus += (_, _) => ShowStyle();
            page.TextChanged += (_, _) => TakeNativeText();
            CommandManager.AddPreviewCanExecuteHandler(page, OnCanExecute);
            CommandManager.AddPreviewExecutedHandler(page, OnExecute);
            // Text dragged out of the box would leave it without a step in this dialog's Undo.
            DragDrop.AddPreviewQueryContinueDragHandler(page, (_, e) => { e.Action = DragAction.Cancel; e.Handled = true; });
            window.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Save(); }
            };
            window.Content = shell;
            window.ContentRendered += (_, _) => page.Focus();
            Render();
        }

        internal bool Show() => window.ShowDialog() == true;

        private void ShowStatus(string message)
        {
            if (status.Text == message) return;
            status.Text = message;
            if (message.Length > 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private void Render()
        {
            rendering = true;
            try
            {
                // Screen readers read the document that the box had first, so it stays and gets new lines.
                var lines = page.Document.Blocks;
                lines.Clear();
                Paragraph? line = null;
                Run? run = null;
                Item? previous = null;
                foreach (var item in draft.Items)
                {
                    if (item.Mark)
                    {
                        lines.Add(line = new Paragraph { Margin = new Thickness(0), Tag = item });
                        Look(line, item.Style);
                        run = null;
                    }
                    else if (item.Field != null)
                    {
                        // One symbol for the caret, so nothing can be typed inside it.
                        var text = new TextBlock { Text = "{" + item.Field + "}", Background = FieldBrush, IsHitTestVisible = false };
                        var chip = new InlineUIContainer(text) { BaselineAlignment = BaselineAlignment.TextBottom, Tag = item };
                        Look(chip, item.Style);
                        text.TextDecorations = Decorations(item.Style);
                        line!.Inlines.Add(chip);
                        run = null;
                    }
                    else if (run != null && previous!.Element == item.Element && previous.Style.SameAs(item.Style)) run.Text += item.Char;
                    else
                    {
                        line!.Inlines.Add(run = new Run(item.Char.ToString()) { Tag = item, TextDecorations = Decorations(item.Style) });
                        Look(run, item.Style);
                    }
                    previous = item;
                }
                page.Selection.Select(PointerAt(selection.Anchor), PointerAt(selection.Focus));
            }
            finally { rendering = false; }
            ShowStyle();
        }

        private static readonly Brush FieldBrush = new SolidColorBrush(Color.FromRgb(0xE4, 0xEB, 0xF7));

        private static void Look(System.Windows.Documents.TextElement target, Style style)
        {
            var font = style.Font;
            if (InstalledFonts.TryGetValue(font.Family, out var face)) target.FontFamily = face;
            target.FontSize = Math.Max(1, Math.Min(400, font.Size)) * 96d / 72;
            target.FontWeight = font.Bold ? FontWeights.Bold : FontWeights.Normal;
            target.FontStyle = font.Italic ? FontStyles.Italic : FontStyles.Normal;
            target.Foreground = ColorBrush(style.Color) ?? Brushes.Black;
        }

        private static TextDecorationCollection Decorations(Style style)
        {
            var lines = new TextDecorationCollection();
            if (style.Font.Underline) lines.Add(TextDecorations.Underline);
            if (style.Font.Strikeout) lines.Add(TextDecorations.Strikethrough);
            return lines;
        }

        private static int Length(Inline inline) => inline is Run run ? run.Text.Length : 1;
        private static int Length(FlowDocument document) => document.Blocks.OfType<Paragraph>().Sum(line => 1 + Inlines(line.Inlines).Sum(Length));

        // The box can put what an input method writes in a span of its own.
        private static IEnumerable<Inline> Inlines(InlineCollection inlines) => inlines.SelectMany(i => i is Span span ? Inlines(span.Inlines) : new[] { i });

        // Between a position of the draft and a place in the document. Both have the same lines, runs and fields.
        private TextPointer PointerAt(int position)
        {
            int at = 0;
            Paragraph? last = null;
            foreach (var line in page.Document.Blocks.OfType<Paragraph>())
            {
                last = line;
                at++;
                if (position <= at) return line.ContentStart;
                foreach (var inline in Inlines(line.Inlines))
                {
                    int length = Length(inline);
                    if (position <= at + length)
                        return inline is Run run ? run.ContentStart.GetPositionAtOffset(position - at) ?? run.ContentEnd : position == at ? inline.ElementStart : inline.ElementEnd;
                    at += length;
                }
            }
            return last?.ContentEnd ?? page.Document.ContentEnd;
        }

        private int PositionOf(TextPointer pointer)
        {
            int at = 0;
            foreach (var line in page.Document.Blocks.OfType<Paragraph>())
            {
                at++;
                if (pointer.CompareTo(line.ElementEnd) > 0)
                {
                    at += Inlines(line.Inlines).Sum(Length);
                    continue;
                }
                foreach (var inline in Inlines(line.Inlines))
                {
                    if (pointer.CompareTo(inline.ElementEnd) >= 0) { at += Length(inline); continue; }
                    return inline is Run run && pointer.CompareTo(run.ContentStart) > 0
                        ? at + Math.Min(run.Text.Length, run.ContentStart.GetOffsetToPosition(pointer)) : at;
                }
                return at;
            }
            return draft.End;
        }

        private void ReadSelection()
        {
            if (rendering) return;
            var end = page.Selection.End;
            int from = PositionOf(page.Selection.Start), to = PositionOf(end);
            // The caret of a selection made to the left stands at its start.
            var read = page.CaretPosition.CompareTo(end) < 0 ? new Range(to, from) : new Range(from, to);
            if (read.Anchor == selection.Anchor && read.Focus == selection.Focus) return;
            selection = read;
            // The caret also moves while an input method writes. That is one step in the chosen style.
            if (!composing && Length(page.Document) == draft.End)
            {
                pending = null;
                draft.Pause();
            }
            ShowStyle();
        }

        // An input method writes in the box itself. Its text goes into the draft as it is, and the document stays, because
        // a new one would end the composition.
        private void TakeNativeText()
        {
            if (rendering) return;
            var items = new List<Item>();
            foreach (var line in page.Document.Blocks.OfType<Paragraph>())
            {
                var mark = line.Tag as Item ?? items.LastOrDefault(i => i.Mark) ?? draft.Items[0];
                items.Add(mark.Copy());
                foreach (var inline in Inlines(line.Inlines))
                {
                    if (inline is InlineUIContainer { Tag: Item chip }) { items.Add(chip); continue; }
                    if (inline is not Run run) continue;
                    var near = run.Tag as Item ?? items[items.Count - 1];
                    foreach (char c in run.Text)
                        if (!char.IsControl(c) || c == '\t') items.Add(new Item { Char = c, Style = near.Style, Element = near.Field != null ? null : near.Element });
                }
            }
            if (items.Count > 0) draft.Adopt(items, selection, pending, composed);
        }

        private IReadOnlyList<Style> Styles() => selection.IsEmpty && pending != null ? new[] { pending } : draft.Styles(selection);

        private void ShowStyle()
        {
            var styles = Styles();
            bool Same(Func<Style, object> read) => styles.All(s => read(s).Equals(read(styles[0])));
            refreshing = true;
            if (!family.IsKeyboardFocusWithin) family.Text = Same(s => s.Font.Family) ? styles[0].Font.Family : "";
            if (!size.IsKeyboardFocusWithin) size.Text = Same(s => s.Font.Size) ? styles[0].Font.Size.ToString(CultureInfo.CurrentCulture) : "";
            string ink = Same(s => s.Color) ? styles[0].Color : "";
            if (!color.IsKeyboardFocusWithin) color.Text = ink;
            swatch.Background = ColorBrush(ink) ?? (Same(s => s.Color) ? Brushes.Black : Brushes.Transparent);
            bold.IsChecked = Same(s => s.Font.Bold) ? styles[0].Font.Bold : null;
            italic.IsChecked = Same(s => s.Font.Italic) ? styles[0].Font.Italic : null;
            underline.IsChecked = Same(s => s.Font.Underline) ? styles[0].Font.Underline : null;
            refreshing = false;
        }

        private void SetStyle(Func<Style, Style> change)
        {
            ShowStatus("");
            if (selection.IsEmpty)
            {
                pending = change(pending ?? draft.StyleAt(selection.Start));
                bool emptyLine = draft.Items[selection.Start - 1].Mark && (selection.Start >= draft.End || draft.Items[selection.Start].Mark);
                // An empty line has a style of its own.
                if (!emptyLine) { ShowStyle(); return; }
            }
            draft.Format(selection, change);
            Render();
        }

        private void FlipStyle(Func<Style, bool> read, Func<Style, bool, Style> write)
        {
            bool on = !Styles().All(read);
            SetStyle(style => write(style, on));
        }

        private bool SetFamily()
        {
            string value = family.Text.Trim();
            if (refreshing || value.Length == 0 || Styles().All(s => s.Font.Family == value)) return true;
            if (value.Length > 128 || value.Any(char.IsControl)) { ShowStatus("Enter a font family."); return false; }
            SetStyle(s => s.With(family: value));
            return true;
        }

        private bool SetSize()
        {
            if (refreshing || size.Text.Trim().Length == 0) return true;
            if (!double.TryParse(size.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out double points) || !(points >= 1 && points <= 255) ||
                Math.Abs(points * 20 - Math.Round(points * 20)) > .000001)
            {
                ShowStatus("Use a size from 1 to 255 points, in steps of 0.05.");
                return false;
            }
            if (!Styles().All(s => s.Font.Size == points)) SetStyle(s => s.With(size: points));
            ShowStatus("");
            return true;
        }

        private bool SetColor()
        {
            string value = color.Text.Trim().ToUpperInvariant();
            if (refreshing || value.Length == 0 || Styles().All(s => s.Color == value)) return true;
            if (ColorBrush(value) == null) { ShowStatus("Enter a color as #RRGGBB."); return false; }
            SetStyle(s => s.With(color: value));
            return true;
        }

        private void ChooseColor()
        {
            using var chooser = new System.Windows.Forms.ColorDialog { FullOpen = true };
            if (ColorBrush(Styles()[0].Color) is SolidColorBrush brush)
                chooser.Color = System.Drawing.Color.FromArgb(brush.Color.R, brush.Color.G, brush.Color.B);
            if (chooser.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            string value = "#" + (chooser.Color.ToArgb() & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
            SetStyle(s => s.With(color: value));
            page.Focus();
        }

        private void Put(int start, int end, IReadOnlyList<Item> added, bool isTyping = false)
        {
            int caret = draft.Replace(start, end, added, selection, isTyping);
            selection = new Range(caret, caret);
            if (!isTyping) pending = null;
            ShowStatus("");
            Render();
            page.CaretPosition.Paragraph?.BringIntoView();
        }

        private void Type(string text)
        {
            var style = pending ?? (!selection.IsEmpty && !draft.Items[selection.Start].Mark ? draft.Items[selection.Start].Style : null);
            Put(selection.Start, selection.End, draft.TextItems(text, selection.Start, style), true);
        }

        private void InsertField()
        {
            if ((field.SelectedItem as ComboBoxItem)?.Tag is not TemplateFieldChoice choice) return;
            Put(selection.Start, selection.End, new[] { new Item { Field = choice.Source, Kind = choice.Kind, Style = pending ?? draft.StyleAt(selection.Start) } });
            page.Focus();
        }

        private void Delete(int step, bool word)
        {
            int start = selection.Start, end = selection.End;
            if (start == end)
            {
                int to = draft.Neighbor(start, step, word);
                (start, end) = (Math.Min(start, to), Math.Max(end, to));
            }
            if (start < end) Put(start, end, Array.Empty<Item>());
        }

        private void Travel(Range? to)
        {
            if (to is not { } step) return;
            selection = new Range(Math.Min(step.Anchor, draft.End), Math.Min(step.Focus, draft.End));
            pending = null;
            Render();
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            var keys = Keyboard.Modifiers;
            bool plain = keys is ModifierKeys.None or ModifierKeys.Shift, control = keys == ModifierKeys.Control;
            e.Handled = true;
            if (e.Key == Key.Enter && plain) Type("\n");
            else if (e.Key == Key.Space && plain) Type(" ");
            else if (e.Key is Key.Back or Key.Delete && (plain || control)) Delete(e.Key == Key.Back ? -1 : 1, control);
            else if (e.Key == Key.B && control) FlipStyle(s => s.Font.Bold, (s, on) => s.With(bold: on));
            else if (e.Key == Key.I && control) FlipStyle(s => s.Font.Italic, (s, on) => s.With(italic: on));
            else if (e.Key == Key.U && control) FlipStyle(s => s.Font.Underline, (s, on) => s.With(underline: on));
            else if (e.Key == Key.Z && control) Travel(draft.Undo(selection));
            else if (e.Key == Key.Y && control || e.Key == Key.Z && keys == (ModifierKeys.Control | ModifierKeys.Shift)) Travel(draft.Redo(selection));
            else e.Handled = false;
        }

        // The commands of the box that only move the caret or select. All others would change its document.
        private static bool MovesOnly(RoutedCommand command) => command == ApplicationCommands.SelectAll ||
            command.OwnerType == typeof(EditingCommands) && (command.Name.StartsWith("Move", StringComparison.Ordinal) || command.Name.StartsWith("Select", StringComparison.Ordinal));

        private void OnCanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            if (e.Command != ApplicationCommands.Cut && e.Command != ApplicationCommands.Copy && e.Command != ApplicationCommands.Paste) return;
            // Another program can hold the clipboard, so Paste looks into it only when it runs.
            e.CanExecute = e.Command == ApplicationCommands.Paste || !selection.IsEmpty;
            e.Handled = true;
        }

        private void OnExecute(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Command is not RoutedCommand command || MovesOnly(command) || command.OwnerType != typeof(EditingCommands) && command.OwnerType != typeof(ApplicationCommands)) return;
            e.Handled = true;
            if (command == ApplicationCommands.Copy || command == ApplicationCommands.Cut)
            {
                if (selection.IsEmpty || !Copy(command == ApplicationCommands.Cut)) return;
                if (command == ApplicationCommands.Cut) Put(selection.Start, selection.End, Array.Empty<Item>());
            }
            else if (command == ApplicationCommands.Paste) Paste();
        }

        private bool Copy(bool cut)
        {
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, draft.Text(selection.Start, selection.End));
            data.SetData(ClipboardFormat, Convert.ToBase64String(EngineJson.Serialize(draft.Copy(selection.Start, selection.End, cut))));
            try { Clipboard.SetDataObject(data, true); }
            catch (System.Runtime.InteropServices.COMException) { ShowStatus("Another program uses the clipboard. Try again."); return false; }
            return true;
        }

        private void Paste()
        {
            string? copied, text;
            try { (copied, text) = (Clipboard.GetData(ClipboardFormat) as string, Clipboard.GetText()); }
            catch (System.Runtime.InteropServices.COMException) { ShowStatus("Another program uses the clipboard. Try again."); return; }
            if (copied == null)
            {
                if (text.Length > 0) Put(selection.Start, selection.End, draft.TextItems(text, selection.Start, pending));
                return;
            }
            TemplateTextClip clip;
            try { clip = EngineJson.Deserialize<TemplateTextClip>(Convert.FromBase64String(copied)); }
            catch (Exception e) when (e is FormatException or System.Runtime.Serialization.SerializationException)
            {
                ShowStatus("Another version of RptStudio copied this text. Copy it again.");
                return;
            }
            var added = draft.Paste(clip, selection, model.Fields, out var missing);
            if (added.Count > 0) Put(selection.Start, selection.End, added);
            if (missing.Count > 0) ShowStatus("Not pasted, because this report cannot insert it: " + string.Join(", ", missing) + ".");
        }

        private void Save()
        {
            if (!SetFamily() || !SetSize() || !SetColor()) return;
            var paragraphs = draft.Paragraphs();
            if (TextObjectDraft.Same(paragraphs, original)) { window.DialogResult = false; return; }
            if (apply(paragraphs) is { } error) { ShowStatus(error); page.Focus(); }
            else window.DialogResult = true;
        }
    }
}
