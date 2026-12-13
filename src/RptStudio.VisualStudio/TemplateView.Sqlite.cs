using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class SqliteSchema
{
    [DataMember] public DatabaseTable[] Tables { get; set; } = [];
    [DataMember] public int Skipped { get; set; }
}

[DataContract]
internal sealed class DatabaseTable
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public DatabaseColumn[] Columns { get; set; } = [];
    [DataMember] public int Skipped { get; set; }
    [DataMember] public int Id { get; set; }
    [DataMember] public string? Schema { get; set; }
    [DataMember] public bool IsView { get; set; }
    public string Label => Schema == null ? Name : Schema + "." + Name + (IsView ? "  ·  View" : "  ·  Table");
}

[DataContract]
internal sealed class DatabaseColumn
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? SqlType { get; set; }
    public string Label => Name + "  ·  " + (SqlType == null ? Type : SqlType + " → " + Type);
}

[DataContract]
internal sealed class SqliteCreation
{
    [DataMember] public string Database { get; set; } = "";
    [DataMember] public string Table { get; set; } = "";
    [DataMember] public DatabaseColumn[] Columns { get; set; } = [];
    [DataMember] public string Target { get; set; } = "";
}

internal sealed partial class TemplateView
{
    internal static SqliteCreation? ChooseSqliteFields(string path, SqliteSchema schema)
    {
        var table = ChooseDatabaseFields(schema.Tables, "SQLite", "RptStudioSqliteFields", schema.Skipped != 0);
        return table == null ? null : new SqliteCreation { Database = path, Table = table.Name, Columns = table.Columns };
    }

    private static DatabaseTable? ChooseDatabaseFields(DatabaseTable[] catalog, string source, string id, bool skipped = false)
    {
        var (window, body, next, status) = ParameterDialog(Application.Current?.MainWindow,
            "New report from " + source, id, 510, 570, "Next");
        string label = catalog[0].Schema == null ? "Table" : "Table or view";
        var tables = Named(new ComboBox
        {
            ItemsSource = catalog, DisplayMemberPath = nameof(DatabaseTable.Label),
            IsTextSearchEnabled = true, MinHeight = 26
        }, label, id + "Table");
        body.Children.Add(ParameterLabel("_" + label, tables));
        body.Children.Add(tables);
        Note($"The report saves the field definitions. Use Refresh from {source} in Print preview to load rows.");
        if (skipped) Note("Only tables with supported text and numeric fields are shown.");

        var actions = new DockPanel { Margin = new Thickness(0, 16, 0, 6) };
        var all = DialogButton("Select all", id + "All");
        var none = DialogButton("Clear", id + "None");
        DockPanel.SetDock(none, Dock.Right);
        DockPanel.SetDock(all, Dock.Right);
        actions.Children.Add(none);
        actions.Children.Add(all);
        var title = new TextBlock { Text = "Fields", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        UseDesignerTextColor(title);
        actions.Children.Add(title);
        body.Children.Add(actions);
        var choices = new StackPanel();
        body.Children.Add(choices);
        var inputs = new List<CheckBox>();
        bool changing = false;
        DatabaseTable? selected = null;
        void Note(string text)
        {
            var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
            UseDesignerTextColor(note);
            body.Children.Add(note);
        }
        void Update()
        {
            if (changing || tables.SelectedItem is not DatabaseTable item) return;
            int count = inputs.Count(b => b.IsChecked == true);
            next.IsEnabled = count is > 0 and <= 256;
            all.IsEnabled = inputs.Count <= 256 && count != inputs.Count;
            none.IsEnabled = count > 0;
            string omitted = item.Skipped == 0 ? "" : $" Hidden or unsupported columns omitted ({item.Skipped}).";
            status((next.IsEnabled ? $"{count} of {inputs.Count} selected." : "Select between 1 and 256 fields.") + omitted);
        }
        void SetAll(bool value)
        {
            changing = true;
            foreach (var box in inputs) box.IsChecked = value;
            changing = false;
            Update();
        }
        tables.SelectionChanged += (_, _) =>
        {
            choices.Children.Clear();
            inputs.Clear();
            if (tables.SelectedItem is not DatabaseTable item) return;
            foreach (var column in item.Columns)
            {
                string field = column.Label;
                var box = Named(new CheckBox
                {
                    Content = new TextBlock { Text = field, TextWrapping = TextWrapping.Wrap },
                    IsChecked = item.Columns.Length <= 256, Margin = new Thickness(2, 4, 2, 4)
                }, field, id + "Field" + inputs.Count);
                UseDesignerTextColor(box);
                box.Checked += (_, _) => Update();
                box.Unchecked += (_, _) => Update();
                inputs.Add(box);
                choices.Children.Add(box);
            }
            Update();
        };
        all.Click += (_, _) => SetAll(true);
        none.Click += (_, _) => SetAll(false);
        next.Click += (_, _) =>
        {
            if (tables.SelectedItem is not DatabaseTable item) return;
            item.Columns = item.Columns.Where((_, index) => inputs[index].IsChecked == true).ToArray();
            selected = item;
            window.DialogResult = true;
        };
        tables.SelectedIndex = 0;
        window.Loaded += (_, _) => tables.Focus();
        return window.ShowDialog() == true ? selected : null;
    }
}
