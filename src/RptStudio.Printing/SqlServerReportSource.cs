using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Text.RegularExpressions;
using RptStudio.Core;

namespace RptStudio.Printing;

// Only the editor host supplies the connection. Never read these values from a report.
public sealed record SqlServerDatabase(string Server, string Database);
public sealed record SqlServerColumn(string Name, string Type, string SqlType);
public sealed record SqlServerObject(int Id, string Schema, string Name, bool IsView, SqlServerColumn[] Columns, int Skipped);
public sealed record SqlServerSelection(SqlServerDatabase Connection, SqlServerObject Table, string? OrderBy);

public static partial class SqlServerReportSource
{
    // Show columns of user tables and views only. Do not run a stored command to discover its schema.
    internal const string CatalogQuery = """
        SELECT TOP (32769) o.object_id, s.name, o.name, RTRIM(o.type), c.name, t.name, CONVERT(int, c.precision)
        FROM sys.objects AS o
        JOIN sys.schemas AS s ON s.schema_id = o.schema_id
        JOIN sys.columns AS c ON c.object_id = o.object_id
        JOIN sys.types AS t ON t.user_type_id = c.system_type_id
        WHERE o.type IN ('U','V') AND o.is_ms_shipped = 0 AND c.is_hidden = 0 AND c.encryption_type IS NULL
        ORDER BY s.name, o.name, o.object_id, c.column_id
        """;

    public static SqlServerObject[] Inspect(SqlServerDatabase database) => WithConnection(database, Catalog);

    public static byte[] Create(SqlServerSelection selection) =>
        Create(selection, Inspect(selection?.Connection ?? throw MissingChoice()));

    internal static byte[] Create(SqlServerSelection selection, SqlServerObject[] catalog)
    {
        var table = Resolve(selection, catalog);
        return ReportDocument.CreateFromTable(table.Name, table.Columns.Select(c =>
            new TableColumn(c.Name, Enum.Parse<TableColumnType>(c.Type))).ToArray());
    }

    internal static string ConnectionString(SqlServerDatabase database, int driver = 18)
    {
        const string serverPattern = @"\A(?:\(localdb\)\\[A-Za-z0-9_.-]+|(?:\.|[A-Za-z0-9_][A-Za-z0-9_.-]*)(?:\\[A-Za-z0-9_$-]+|,[0-9]{1,5})?)\z";
        if (database?.Server is not { Length: > 0 and <= 255 } server ||
            !Regex.IsMatch(server, serverPattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase) ||
            server.Contains(',') && int.Parse(server[(server.IndexOf(',') + 1)..]) is < 1 or > 65535)
            throw new ArgumentException(@"Enter a SQL Server name, server\instance or server,port.");
        if (database.Database is not { Length: > 0 and <= 128 } name || name.Trim() != name ||
            name.Any(char.IsControl) || name.IndexOfAny([';', '{', '}', '=']) >= 0)
            throw new ArgumentException("Enter a database name without connection options.");

        return new OdbcConnectionStringBuilder
        {
            Driver = $"ODBC Driver {driver} for SQL Server",
            ["Server"] = server, ["Database"] = name,
            ["Trusted_Connection"] = "Yes", ["TrustServerCertificate"] = "No",
            // LocalDB uses a local pipe. Require TLS for every ordinary endpoint, including loopback.
            ["Encrypt"] = IsLocalDb(server) ? "No" : "Yes",
            ["ApplicationIntent"] = "ReadOnly", ["APP"] = "RptStudio"
        }.ConnectionString;
    }

    private static bool IsLocalDb(string server) => server.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase);

    private static T WithConnection<T>(SqlServerDatabase source, Func<OdbcConnection, T> read)
    {
        const string driver = "Install the 64-bit Microsoft ODBC Driver 18 for SQL Server and its ODBC driver manager.";
        bool connected = false;
        try
        {
            string settings = ConnectionString(source);
            if (IsLocalDb(source.Server) && !OperatingSystem.IsWindows())
                throw new InvalidDataException("SQL Server Express LocalDB requires Windows.");
            using var connection = new OdbcConnection(settings) { ConnectionTimeout = 12 };
            try { connection.Open(); }
            catch (OdbcException ex) when (MissingDriver(ex))
            {
                // Some Visual Studio installations include only driver 17. Keep the same transport settings.
                connection.ConnectionString = ConnectionString(source, 17);
                connection.Open();
            }
            connected = true;
            return read(connection);
        }
        catch (OdbcException ex)
        {
            if (MissingDriver(ex)) throw new InvalidDataException(driver);
            // Driver messages can include a connection, query or row. Share only standard codes.
            throw new InvalidDataException(ReadError(connected, ex.Errors.Cast<OdbcError>()
                .Select(e => (e.SQLState, e.NativeError))));
        }
        catch (Exception ex) when (ex is DllNotFoundException or PlatformNotSupportedException or TypeInitializationException)
        {
            throw new InvalidDataException(driver);
        }

        static bool MissingDriver(OdbcException ex) => ex.Errors.Cast<OdbcError>()
            .Any(e => e.SQLState is "IM002" or "IM003" || e.SQLState == "01000" && e.Message.Contains("Can't open lib", StringComparison.OrdinalIgnoreCase));
    }

    internal static string ReadError(bool connected, IEnumerable<(string? State, int Number)> errors)
    {
        var codes = errors.Where(e => e.State != null && Regex.IsMatch(e.State, @"\A[A-Z0-9]{5}\z")).Distinct().ToArray();
        string message = codes.Any(e => e.State is "HYT00" or "HYT01")
            ? "SQL Server took too long. Check the server or choose a smaller source."
            : connected ? "Cannot read from SQL Server. Check your account's read access and the selected fields."
            : "Cannot connect to SQL Server. Check the server, database, trusted certificate and your account.";
        if (codes.Length == 0) return message;
        return message + " ODBC " + string.Join(", ", codes.Take(3).Select(e =>
            FormattableString.Invariant($"{e.State} ({e.Number})"))) + ".";
    }

    private static SqlServerObject[] Catalog(OdbcConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = CatalogQuery;
        command.CommandTimeout = 15;
        using var reader = command.ExecuteReader();
        return ReadCatalog(reader);
    }

    internal static SqlServerObject[] ReadCatalog(DbDataReader reader)
    {
        var result = new List<SqlServerObject>();
        var columns = new List<SqlServerColumn>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? id = null;
        string schema = "", table = "";
        bool view = false, ambiguous = false;
        int count = 0, total = 0;
        while (reader.Read())
        {
            if (++total > 32768) throw new InvalidDataException("Choose a database with at most 32,768 visible columns.");
            int next = reader.GetInt32(0);
            if (id != next)
            {
                Finish();
                id = next;
                schema = reader.GetString(1);
                table = reader.GetString(2);
                view = reader.GetString(3) == "V";
                names.Clear();
                columns.Clear();
                count = 0;
                ambiguous = false;
            }
            count++;
            string name = reader.GetString(4);
            if (!names.Add(name)) ambiguous = true;
            if (!ReportDocument.SupportsColumnName(name) || name.Any(char.IsControl)) continue;
            string sql = reader.GetString(5);
            TableColumnType? type = sql switch
            {
                "nvarchar" or "varchar" or "nchar" or "char" or "uniqueidentifier" => TableColumnType.Text,
                "date" or "smalldatetime" or "datetime" or "datetime2" or "time" or "datetimeoffset" => TableColumnType.Text,
                "tinyint" or "smallint" or "int" or "bigint" or "bit" => TableColumnType.Integer,
                "float" or "real" => TableColumnType.Number,
                "money" or "smallmoney" => TableColumnType.Decimal,
                "numeric" or "decimal" when reader.GetInt32(6) <= 28 => TableColumnType.Decimal,
                _ => null
            };
            if (type.HasValue) columns.Add(new(name, type.Value.ToString(), sql));
        }
        Finish();
        if (result.Count == 0) throw new InvalidDataException("No accessible SQL Server tables or views have supported fields.");
        return result.ToArray();

        void Finish()
        {
            if (id == null || ambiguous || columns.Count == 0 || !ReportDocument.SupportsTableName(table) ||
                table.Any(char.IsControl) || schema.Length is 0 or > 128 || schema.Any(char.IsControl)) return;
            result.Add(new(id.Value, schema, table, view, columns.ToArray(), count - columns.Count));
        }
    }

    // Resolve identities and types against a fresh catalog on the same connection as the SELECT.
    private static SqlServerObject Resolve(SqlServerSelection selection, SqlServerObject[] catalog)
    {
        if (selection?.Table is not { Columns.Length: >= 1 and <= 256 } choice) throw MissingChoice();
        var source = catalog.SingleOrDefault(t => t.Id == choice.Id && t.Schema == choice.Schema &&
            t.Name == choice.Name && t.IsView == choice.IsView);
        if (source == null) throw Changed();
        var picked = new HashSet<SqlServerColumn>();
        foreach (var column in choice.Columns)
            if (column == null || !picked.Add(column)) throw MissingChoice();
        var columns = source.Columns.Where(picked.Contains).ToArray();
        if (columns.Length != picked.Count) throw Changed();
        return source with { Columns = columns };
    }

    private static InvalidDataException MissingChoice() => new("Choose one SQL Server table or view and between 1 and 256 distinct fields.");
    private static InvalidDataException Changed() => new("The SQL Server source or its fields changed. Choose the table or view again.");
}
