using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace RptStudio.VisualStudio;

// Fetch and Import for the List of Values in Create New Parameter and Edit Parameter. Each picker returns the source of
// one engine request, or null when the user cancels. The engine merges and checks the rows; the dialog keeps its rows
// until an answer comes back. The connection and the file stay in the request: the report never stores them.
internal sealed partial class TemplateView
{
    private const int MaxListFileBytes = 1024 * 1024;

    private static TemplateParameterListSource? ChooseListFile(Window owner)
    {
        var picker = new OpenFileDialog { Title = "Import a list of values", Filter = "CSV files (*.csv)|*.csv|Text files (*.txt)|*.txt" };
        if (picker.ShowDialog(owner) != true) return null;
        using var stream = File.OpenRead(picker.FileName);
        if (stream.Length > MaxListFileBytes) throw new IOException("Choose a file of 1 MiB or less. The list is unchanged.");
        string text;
        try
        {
            // No byte order mark may choose another encoding: a UTF-16 file is refused, as in VS Code.
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException) { throw new InvalidDataException("Save the file as UTF-8 text. The list is unchanged."); }
        return new TemplateParameterListSource { Csv = text, FileName = Path.GetFileName(picker.FileName) };
    }

    private static async Task<TemplateParameterListSource?> ChooseSqliteListAsync(Window owner, CancellationToken token)
    {
        var picker = new OpenFileDialog { Title = "Fetch values from SQLite", Filter = "SQLite databases (*.sqlite;*.sqlite3;*.db)|*.sqlite;*.sqlite3;*.db" };
        if (picker.ShowDialog(owner) != true) return null;
        var schema = await EngineClient.InspectSqliteAsync(picker.FileName, token);
        if (token.IsCancellationRequested || ChooseListColumns(owner, schema.Tables, "SQLite") is not var (table, value, label)) return null;
        return new TemplateParameterListSource { Sqlite = picker.FileName, Table = table.Name, ValueColumn = value.Name, LabelColumn = label?.Name };
    }

    private static TemplateParameterListSource? ChooseSqlServerList(Window owner, CancellationToken token)
    {
        if (ConnectSqlServer(owner, token) is not var (connection, catalog) ||
            ChooseListColumns(owner, catalog, "SQL Server") is not var (table, value, label)) return null;
        return new TemplateParameterListSource { SqlServer = connection, Object = table, ValueColumn = value.Name, LabelColumn = label?.Name };
    }

    // The table, the column of values (the keys the report compares) and an optional column of labels.
    private static (DatabaseTable Table, DatabaseColumn Value, DatabaseColumn? Label)? ChooseListColumns(Window owner, DatabaseTable[] catalog, string source)
    {
        const string id = "RptStudioParameterListColumns";
        var (window, body, ok, status) = ParameterDialog(owner, "Fetch values from " + source, id, 490, 360, "Fetch");
        string kind = catalog.Length > 0 && catalog[0].Schema != null ? "Table or view" : "Table";
        var tables = Named(new ComboBox { ItemsSource = catalog, DisplayMemberPath = nameof(DatabaseTable.Label), MinHeight = 26, IsTextSearchEnabled = true },
            kind, id + "Table");
        var values = Named(new ComboBox { DisplayMemberPath = nameof(DatabaseColumn.Label), MinHeight = 26, IsTextSearchEnabled = true }, "Values", id + "Value");
        var labels = Named(new ComboBox { MinHeight = 26, IsTextSearchEnabled = true }, "Labels", id + "Label");
        body.Children.Add(ParameterLabel("_" + kind, tables));
        body.Children.Add(tables);
        body.Children.Add(ParameterLabel("_Values (the keys the report compares)", values));
        body.Children.Add(values);
        body.Children.Add(ParameterLabel("_Labels (shown beside each value)", labels));
        body.Children.Add(labels);
        var note = new TextBlock
        {
            Text = "Each distinct value becomes one row. The report saves the values and labels, not the connection.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0)
        };
        UseDesignerTextColor(note);
        body.Children.Add(note);
        tables.SelectionChanged += (_, _) =>
        {
            var columns = (tables.SelectedItem as DatabaseTable)?.Columns ?? [];
            values.ItemsSource = columns;
            values.SelectedIndex = columns.Length > 0 ? 0 : -1;
            labels.Items.Clear();
            labels.Items.Add(new ComboBoxItem { Content = "(no labels)" });
            foreach (var column in columns) labels.Items.Add(new ComboBoxItem { Content = column.Label, Tag = column });
            labels.SelectedIndex = 0;
        };
        values.SelectionChanged += (_, _) => ok.IsEnabled = values.SelectedItem != null;
        ok.Click += (_, _) => window.DialogResult = true;
        if (catalog.Length == 0) status("The source has no tables with supported fields.");
        tables.SelectedIndex = catalog.Length > 0 ? 0 : -1;
        ok.IsEnabled = values.SelectedItem != null;
        window.Loaded += (_, _) => tables.Focus();
        if (window.ShowDialog() != true || tables.SelectedItem is not DatabaseTable table || values.SelectedItem is not DatabaseColumn value) return null;
        return (table, value, (labels.SelectedItem as ComboBoxItem)?.Tag as DatabaseColumn);
    }
}
