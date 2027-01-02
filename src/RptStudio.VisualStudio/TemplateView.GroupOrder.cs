using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

// The order of a report group: ascending, descending, named groups in the user's order, or a formula.
// The report engine checks the names, the conditions and the formula. Its message shows in the dialog.
internal sealed partial class TemplateView
{
    private static readonly (string Value, string Text)[] GroupOrders =
    {
        ("Ascending", "In ascending order"), ("Descending", "In descending order"), ("Specified", "In specified order"), ("Formula", "From a formula")
    };
    private static readonly (string Value, string Text)[] GroupOthers =
    {
        ("Together", "Put them together in one group"), ("Separate", "Leave them in their own groups"), ("Discard", "Discard them")
    };
    private static readonly Dictionary<string, string> GroupComparisons = new()
    {
        ["Equal"] = "is equal to", ["NotEqual"] = "is not equal to", ["OneOf"] = "is one of", ["Less"] = "is less than",
        ["LessOrEqual"] = "is less than or equal to", ["Greater"] = "is greater than", ["GreaterOrEqual"] = "is greater than or equal to",
        ["Between"] = "is between", ["StartsWith"] = "starts with", ["Like"] = "is like", ["Formula"] = "formula"
    };
    private readonly Func<TemplateGroupOrderChange, string?> setGroupOrder;
    private readonly Button changeGroupOrder = new() { Content = "_Specified order or formula…", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 4, 0, 4) };
    private const int MaximumRankCount = 32767, NewRankCount = 5;
    private const string RemoveRanking = "Unranked";
    private readonly Button changeGroupRanking = new() { Content = "_Top N or Bottom N…", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 4, 0, 4) };

    private sealed class NamedGroupRow
    {
        public Grid Panel = new() { Margin = new Thickness(0, 0, 0, 3) };
        public TextBox Name = new() { MaxLength = 254, VerticalContentAlignment = VerticalAlignment.Center };
        public ComboBox Operator = new() { Margin = new Thickness(4, 0, 0, 0) };
        // A condition can have several lines.
        public TextBox Value = new() { VerticalContentAlignment = VerticalAlignment.Center, MaxLines = 4, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(4, 0, 0, 0) };
        public TextBox To = new() { VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        public Button Up = RowButton("↑"), Down = RowButton("↓"), Remove = RowButton("×");

        public string Comparison => (Operator.SelectedItem as ComboBoxItem)?.Tag as string ?? "Equal";

        private static Button RowButton(string glyph) => new() { Content = glyph, MinWidth = 26, Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(3, 0, 0, 0) };
    }

    // How the inspector describes an order that has no radio button.
    private static string GroupOrderText(TemplateGroup group) => group.Order switch
    {
        "Specified" when group.OrderDetails?.Named is { } named =>
            "Specified order, " + named.Length.ToString(CultureInfo.InvariantCulture) + (named.Length == 1 ? " named group" : " named groups"),
        "Specified" => "Specified order",
        "Formula" => "Determined by formula",
        "OriginalOrder" => "Original order",
        _ => group.Order
    };

    private void ShowGroupOrder()
    {
        if (SelectionReadOnly || selectedGroup is not { CanSetOrder: true } group) return;
        CommitTextEdit();
        const string id = "RptStudioGroupOrder";
        string scope = ParameterScope, stored = GroupValue(group, GroupSetting.Order);
        string? revision = RootLayout.Revision;
        var details = group.OrderDetails ?? new TemplateGroupOrderDetails();
        var (window, content, ok, status) = ParameterDialog(ParameterOwner, "Order of the group on " + group.Field, id + "Dialog", 660, 620, "OK");

        ComboBox Choices(IEnumerable<(string Value, string Text)> items, string selected, string name, string automationId)
        {
            var box = Named(new ComboBox(), name, automationId);
            foreach (var (value, text) in items) box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
            box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, selected)) ?? box.Items[0];
            return box;
        }
        string Chosen(ComboBox box) => (string)((ComboBoxItem)box.SelectedItem).Tag;
        TextBlock Note(string text)
        {
            var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 4) };
            UseDesignerTextColor(note);
            return note;
        }

        // The dialog can replace an original order, but not choose it.
        var choice = Choices(stored == "OriginalOrder" ? new[] { (stored, "In original order") }.Concat(GroupOrders) : GroupOrders, stored, "Print the groups", id + "Choice");
        content.Children.Add(ParameterLabel("_Print the groups", choice));
        content.Children.Add(choice);
        if (group.NamedGroupOperators == null)
        {
            foreach (ComboBoxItem item in choice.Items) if (Equals(item.Tag, "Specified")) item.IsEnabled = false;
            content.Children.Add(Note("RptStudio can store a specified order for groups on a text or a number."));
        }

        var specified = new StackPanel();
        content.Children.Add(specified);
        var listPanel = new StackPanel { Margin = new Thickness(6) };
        specified.Children.Add(new GroupBox { Header = "Named groups", Content = listPanel, Margin = new Thickness(0, 10, 0, 0) });
        listPanel.Children.Add(Note("The groups print from the top down. A record goes to the first group whose condition it meets."));
        var rowsPanel = new StackPanel();
        var rows = new List<NamedGroupRow>();
        var add = Named(new Button { Content = "Add _group", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 3, 0, 0) },
            "Add group", id + "Add");
        listPanel.Children.Add(rowsPanel);
        listPanel.Children.Add(add);

        // No stored report shows how Crystal keeps "Discard", so RptStudio only keeps one that is there.
        var others = Choices(GroupOthers.Where(o => o.Value != "Discard" || details.Others == "Discard"), details.Others ?? "Together", "All other records", id + "Others");
        specified.Children.Add(ParameterLabel("All _other records", others));
        specified.Children.Add(others);
        var othersName = Named(new TextBox { MaxLength = 254, Text = details.OthersName ?? "Others" }, "Name of that group", id + "OthersName");
        var othersNameLabel = ParameterLabel("_Name of that group", othersName);
        specified.Children.Add(othersNameLabel);
        specified.Children.Add(othersName);

        var formulaPanel = new StackPanel();
        content.Children.Add(formulaPanel);
        var syntax = Named(new ComboBox { ItemsSource = new[] { "Crystal", "Basic" }, SelectedItem = details.Syntax == "Basic" ? "Basic" : "Crystal" }, "Syntax", id + "Syntax");
        var formula = Named(new TextBox
        {
            AcceptsReturn = true, MaxLength = 65534, MinLines = 5, MaxLines = 10, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas"), Text = details.Formula ?? ""
        }, "Formula", id + "Formula");
        formulaPanel.Children.Add(ParameterLabel("S_yntax", syntax));
        formulaPanel.Children.Add(syntax);
        formulaPanel.Children.Add(ParameterLabel("_Formula", formula));
        formulaPanel.Children.Add(formula);
        formulaPanel.Children.Add(Note("Return crAscendingOrder, crDescendingOrder or crOriginalOrder. The formula can use parameters."));

        void LayoutRows()
        {
            rowsPanel.Children.Clear();
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                string number = (i + 1).ToString(CultureInfo.InvariantCulture);
                Named(row.Name, "Name of group " + number, id + "Name" + number);
                Named(row.Operator, "Condition of group " + number, id + "Operator" + number);
                Named(row.Value, "Value of group " + number, id + "Value" + number);
                Named(row.To, "Last value of group " + number, id + "To" + number);
                Named(row.Up, "Move group " + number + " up", id + "Up" + number);
                Named(row.Down, "Move group " + number + " down", id + "Down" + number);
                Named(row.Remove, "Remove group " + number, id + "Remove" + number);
                row.Up.IsEnabled = i > 0;
                row.Down.IsEnabled = i < rows.Count - 1;
                rowsPanel.Children.Add(row.Panel);
            }
        }
        NamedGroupRow AddRow(TemplateNamedGroup named)
        {
            var row = new NamedGroupRow();
            row.Name.Text = named.Name;
            row.Value.Text = named.Value;
            row.To.Text = named.To ?? "";
            foreach (string code in group.NamedGroupOperators ?? Array.Empty<string>())
                row.Operator.Items.Add(new ComboBoxItem { Content = GroupComparisons.TryGetValue(code, out string? text) ? text : code, Tag = code });
            row.Operator.SelectedItem = row.Operator.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, named.Operator));
            var star = new GridLength(1, GridUnitType.Star);
            foreach (var width in new[] { star, new GridLength(170), star, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto })
                row.Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            UIElement[] cells = { row.Name, row.Operator, row.Value, row.To, row.Up, row.Down, row.Remove };
            for (int c = 0; c < cells.Length; c++) { Grid.SetColumn(cells[c], c); row.Panel.Children.Add(cells[c]); }
            void ShowRange()
            {
                bool range = row.Comparison == "Between";
                row.To.Visibility = range ? Visibility.Visible : Visibility.Collapsed;
                row.Panel.ColumnDefinitions[3].Width = range ? star : GridLength.Auto;
                row.Value.AcceptsReturn = row.Comparison == "Formula";
                row.Value.ToolTip = row.Comparison switch { "OneOf" => "Separate the values with semicolons, for example North; South", "Formula" => "A condition on {" + group.Field + "}", _ => null };
            }
            // A formula and a value each keep their own text while the user looks at another comparison.
            string other = "";
            bool isFormula = row.Comparison == "Formula";
            row.Operator.SelectionChanged += (_, _) =>
            {
                if (isFormula != (row.Comparison == "Formula"))
                {
                    isFormula = !isFormula;
                    (row.Value.Text, other) = (other, row.Value.Text);
                }
                status("");
                ShowRange();
            };
            foreach (var box in new[] { row.Name, row.Value, row.To }) box.TextChanged += (_, _) => status("");
            ShowRange();
            row.Up.Click += (_, _) => Move(row, -1, row.Up);
            row.Down.Click += (_, _) => Move(row, 1, row.Down);
            row.Remove.Click += (_, _) =>
            {
                int index = rows.IndexOf(row);
                rows.RemoveAt(index);
                LayoutRows();
                status("");
                if (rows.Count == 0) add.Focus();
                else rows[Math.Min(index, rows.Count - 1)].Name.Focus();
            };
            rows.Add(row);
            return row;
        }
        void Move(NamedGroupRow row, int step, Button focus)
        {
            int index = rows.IndexOf(row);
            if (index + step < 0 || index + step >= rows.Count) return;
            rows.RemoveAt(index);
            rows.Insert(index + step, row);
            LayoutRows();
            status("");
            if (focus.IsEnabled) focus.Focus();
            else row.Name.Focus();
        }
        void ShowChoice()
        {
            string order = Chosen(choice);
            specified.Visibility = order == "Specified" ? Visibility.Visible : Visibility.Collapsed;
            formulaPanel.Visibility = order == "Formula" ? Visibility.Visible : Visibility.Collapsed;
            othersName.Visibility = othersNameLabel.Visibility = Chosen(others) == "Together" ? Visibility.Visible : Visibility.Collapsed;
            if (order == "Specified" && rows.Count == 0) { AddRow(new TemplateNamedGroup()); LayoutRows(); }
        }
        foreach (var named in details.Named ?? Array.Empty<TemplateNamedGroup>()) AddRow(named);
        LayoutRows();
        add.Click += (_, _) => { var row = AddRow(new TemplateNamedGroup()); LayoutRows(); status(""); row.Name.Focus(); };
        choice.SelectionChanged += (_, _) => { status(""); ShowChoice(); };
        others.SelectionChanged += (_, _) => { status(""); ShowChoice(); };
        othersName.TextChanged += (_, _) => status("");
        formula.TextChanged += (_, _) => status("");
        syntax.SelectionChanged += (_, _) => status("");
        ShowChoice();

        ok.Click += (_, _) =>
        {
            string order = Chosen(choice);
            if (order == stored && details.Named == null && details.Formula == null) { window.DialogResult = false; return; }
            if (RootLayout.Revision != revision || ParameterScope != scope) { status("The report changed. Close the dialog and try again."); return; }
            var change = new TemplateGroupOrderChange { Scope = scope, Group = group.Id, Order = order };
            if (order == "Specified")
                change.Details = new TemplateGroupOrderDetails
                {
                    Named = rows.Select(r => new TemplateNamedGroup { Name = r.Name.Text, Operator = r.Comparison, Value = r.Value.Text, To = r.Comparison == "Between" ? r.To.Text : null }).ToArray(),
                    // A choice that has no group for the others keeps the stored name.
                    Others = Chosen(others), OthersName = Chosen(others) == "Together" ? othersName.Text : null
                };
            else if (order == "Formula")
                change.Details = new TemplateGroupOrderDetails { Formula = formula.Text, Syntax = syntax.SelectedItem as string ?? "Crystal" };
            if (setGroupOrder(change) is string error) { status(error); choice.Focus(); return; }
            window.DialogResult = true;
        };
        window.ContentRendered += (_, _) => choice.Focus();
        window.ShowDialog();
        changeGroupOrder.Focus();
    }

    // Top or Bottom for a ranking that can change in place. A count that does not match the order
    // shown for the group leaves the ranking read-only.
    private static string? EditableRankDirection(TemplateGroup group)
    {
        if (group.EditableRankCount is not { } count || count < 1 || count > MaximumRankCount) return null;
        string suffix = " " + count.ToString(CultureInfo.InvariantCulture);
        return group.Order == "Top" + suffix ? "Top" : group.Order == "Bottom" + suffix ? "Bottom" : null;
    }

    // The engine names the summed field only for a group that can get a ranking.
    private static bool CanCreateRanking(TemplateGroup group) =>
        group is { CanEditOrder: true, EditableRankCount: null, RankField.Length: > 0 };

    private void ShowGroupRanking()
    {
        if (SelectionReadOnly || selectedGroup is not { } group) return;
        // Null for a group that has no ranking yet.
        string? stored = EditableRankDirection(group);
        if (stored == null && !CanCreateRanking(group)) return;
        CommitTextEdit();
        const string id = "RptStudioGroupRanking";
        string scope = ParameterScope;
        string? revision = RootLayout.Revision;
        var (window, content, ok, status) = ParameterDialog(ParameterOwner, "Top N or Bottom N of the group on " + group.Field, id + "Dialog", 440, 320, "OK");

        var direction = Named(new ComboBox(), "Show the groups", id + "Direction");
        var choices = new List<(string Value, string Text)> { ("Top", "Top N"), ("Bottom", "Bottom N") };
        if (stored != null && group.CanRemoveRank) choices.Add((RemoveRanking, "Remove ranking"));
        foreach (var (value, text) in choices) direction.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        direction.SelectedIndex = stored == "Bottom" ? 1 : 0;
        string Chosen() => (string)((ComboBoxItem)direction.SelectedItem).Tag;
        content.Children.Add(ParameterLabel("_Show the groups", direction));
        content.Children.Add(direction);
        int initial = stored == null ? NewRankCount : group.EditableRankCount!.Value;
        var count = Named(new TextBox { MaxLength = 5, Text = initial.ToString(CultureInfo.InvariantCulture) }, "Number of groups (N)", id + "Count");
        var countLabel = ParameterLabel("_Number of groups (N)", count);
        content.Children.Add(countLabel);
        content.Children.Add(count);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetAutomationId(note, id + "Note");
        UseDesignerTextColor(note);
        content.Children.Add(note);

        void ShowChoice()
        {
            bool remove = Chosen() == RemoveRanking;
            count.IsEnabled = countLabel.IsEnabled = !remove;
            note.Text = remove ? "The ranking no longer limits which groups print."
                : stored == null ? "Sum of " + group.RankField + " ranks the groups. All other groups will be left out."
                : "The summary that ranks the groups and the choice for the other groups stay as they are.";
            // Focus starts on the count, past the note. A screen reader gets its text from either input.
            AutomationProperties.SetHelpText(direction, note.Text);
            AutomationProperties.SetHelpText(count, note.Text);
        }
        ShowChoice();
        direction.SelectionChanged += (_, _) => { status(""); ShowChoice(); };
        count.TextChanged += (_, _) => status("");
        void Submit(string order, TemplateGroupOrderDetails? details, Control retry)
        {
            if (RootLayout.Revision != revision || ParameterScope != scope) { status("The report changed. Close the dialog and try again."); return; }
            var change = new TemplateGroupOrderChange { Scope = scope, Group = group.Id, Order = order, Details = details };
            if (setGroupOrder(change) is string error) { status(error); retry.Focus(); return; }
            window.DialogResult = true;
        }
        ok.Click += (_, _) =>
        {
            string order = Chosen();
            // A removal ignores the count, also one that is not valid.
            if (order == RemoveRanking) { Submit(order, null, direction); return; }
            if (!int.TryParse(count.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1 || n > MaximumRankCount)
            {
                status(FormattableString.Invariant($"Enter a whole number from 1 to {MaximumRankCount}."));
                count.Focus();
                count.SelectAll();
                return;
            }
            if (order == stored && n == group.EditableRankCount) { window.DialogResult = false; return; }
            Submit(order, new TemplateGroupOrderDetails { RankCount = n }, count);
        };
        window.ContentRendered += (_, _) => { count.Focus(); count.SelectAll(); };
        window.ShowDialog();
        // A change can leave the group without a ranking command.
        if (!changeGroupRanking.Focus()) FocusOutline();
    }
}
