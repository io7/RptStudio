using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class SqlServerDatabase
{
    [DataMember] public string Server { get; set; } = "";
    [DataMember] public string Database { get; set; } = "";
}

[DataContract]
internal sealed class SqlServerSelection
{
    [DataMember] public SqlServerDatabase Connection { get; set; } = new();
    [DataMember] public DatabaseTable Table { get; set; } = new();
    [DataMember] public string? OrderBy { get; set; }
}

[DataContract]
internal sealed class SqlServerCreation
{
    [DataMember] public SqlServerSelection Selection { get; set; } = new();
    [DataMember] public string Target { get; set; } = "";
}

internal sealed partial class TemplateView
{
    // Start with empty inputs every time. Neither the template nor the preview data
    // can choose the destination of the user's integrated login.
    internal static SqlServerSelection? ChooseSqlServer(TemplateLayout? layout, CancellationToken token)
    {
        var required = new HashSet<string>(layout?.DatabaseFields ?? [], StringComparer.Ordinal);
        if (layout != null && (required.Count is 0 or > 256 || layout.Subreports.Length != 0 ||
            required.Select(f => f.Split('.')[0]).Distinct().Count() != 1))
            throw new InvalidDataException("SQL Server preview needs one table or view with up to 256 fields and no subreports.");

        const string id = "RptStudioSqlServer";
        var (window, body, connect, status) = ParameterDialog(Application.Current?.MainWindow,
            "Connect to SQL Server", id, 490, 340, "Connect");
        var server = Named(new TextBox { MaxLength = 255, MinHeight = 25 }, "Server", id + "Server");
        var database = Named(new TextBox { MaxLength = 128, MinHeight = 25 }, "Database", id + "Database");
        body.Children.Add(ParameterLabel(@"_Server (server, server\instance or server,port)", server));
        body.Children.Add(server);
        body.Children.Add(ParameterLabel("_Database", database));
        body.Children.Add(database);
        var note = new TextBlock
        {
            Text = "Use your current account to list tables and views. Connect only to a server you trust. RptStudio does not save the connection.",
            Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap
        };
        UseDesignerTextColor(note);
        body.Children.Add(note);
        connect.IsEnabled = false;
        server.TextChanged += Update;
        database.TextChanged += Update;
        void Update(object sender, TextChangedEventArgs args) =>
            connect.IsEnabled = !string.IsNullOrWhiteSpace(server.Text) && !string.IsNullOrWhiteSpace(database.Text);

        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancel = pending.Token;
        window.Closed += (_, _) => pending.Cancel();
        window.Loaded += (_, _) => server.Focus();
        var connection = new SqlServerDatabase();
        DatabaseTable[] catalog = [];
        connect.Click += (_, _) => _ = ConnectAsync();
        async Task ConnectAsync()
        {
            connect.IsEnabled = server.IsEnabled = database.IsEnabled = false;
            connection.Server = server.Text.Trim();
            connection.Database = database.Text.Trim();
            status("Reading SQL Server tables and views…");
            try
            {
                catalog = await EngineClient.InspectSqlServerAsync(connection, cancel);
                if (cancel.IsCancellationRequested) return;
                if (layout != null)
                {
                    foreach (var table in catalog)
                        table.Columns = table.Columns.Where(c => required.Contains(table.Name + "." + c.Name)).ToArray();
                    catalog = catalog.Where(t => t.Columns.Length == required.Count).ToArray();
                    if (catalog.Length == 0) throw new InvalidDataException("No table or view matches all fields in the report.");
                }
                window.DialogResult = true;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (cancel.IsCancellationRequested) return;
                status(ex.Message);
                connect.IsEnabled = server.IsEnabled = database.IsEnabled = true;
                server.Focus();
            }
        }
        if (window.ShowDialog() != true || token.IsCancellationRequested) return null;
        if (layout != null) return ChooseSqlServerOrder(connection, catalog);
        var picked = ChooseDatabaseFields(catalog, "SQL Server", "RptStudioSqlServerFields");
        return picked == null ? null : new SqlServerSelection { Connection = connection, Table = picked };
    }

    private static SqlServerSelection? ChooseSqlServerOrder(SqlServerDatabase connection, DatabaseTable[] catalog)
    {
        const string id = "RptStudioSqlServerOrder";
        var (window, body, refresh, status) = ParameterDialog(Application.Current?.MainWindow,
            "Refresh from SQL Server", id, 490, 300, "Refresh");
        var tables = Named(new ComboBox { ItemsSource = catalog, DisplayMemberPath = nameof(DatabaseTable.Label),
            MinHeight = 26, IsTextSearchEnabled = true }, "Table or view", id + "Table");
        var order = Named(new ComboBox { DisplayMemberPath = nameof(DatabaseColumn.Label),
            MinHeight = 26, IsTextSearchEnabled = true }, "Order rows by", id + "Field");
        body.Children.Add(ParameterLabel("_Table or view", tables));
        body.Children.Add(tables);
        body.Children.Add(ParameterLabel("_Order rows by (ascending)", order));
        body.Children.Add(order);
        status("Choose a unique field for running totals. Preview supports up to 10,000 rows.");
        refresh.IsEnabled = false;
        tables.SelectionChanged += (_, _) =>
        {
            order.ItemsSource = (tables.SelectedItem as DatabaseTable)?.Columns;
            order.SelectedIndex = order.Items.Count == 1 ? 0 : -1;
        };
        order.SelectionChanged += (_, _) => refresh.IsEnabled = order.SelectedItem != null;
        refresh.Click += (_, _) => window.DialogResult = true;
        tables.SelectedIndex = 0;
        window.Loaded += (_, _) => tables.Focus();
        if (window.ShowDialog() != true || tables.SelectedItem is not DatabaseTable table ||
            order.SelectedItem is not DatabaseColumn key) return null;
        return new SqlServerSelection { Connection = connection, Table = table, OrderBy = key.Name };
    }
}
