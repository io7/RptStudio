using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Runtime;
using Microsoft.Data.Sqlite;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class SqlitePreviewData
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static SqliteConnection LocalDatabase(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path is ['/' or '\\', '/' or '\\', ..] || !File.Exists(path))
            throw new ArgumentException("Choose an existing local SQLite database.");
        return new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false,
            DefaultTimeout = 5 }.ToString());
    }

    internal static void OpenReadOnly(SqliteConnection connection)
    {
        connection.Open();
        SQLitePCL.raw.sqlite3_limit(connection.Handle, SQLitePCL.raw.SQLITE_LIMIT_LENGTH, PrintData.MaxJsonBytes);
        using (var configure = connection.CreateCommand())
        {
            configure.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;";
            configure.ExecuteNonQuery();
        }
    }

    internal static JsonDocument Read(string path, ReportDefinition report, JsonElement previous,
        IReadOnlyDictionary<ReportDefinition, HashSet<string>>? pictures = null, DataClock? read = null)
    {
        using var connection = LocalDatabase(path);
        OpenReadOnly(connection);
        using var transaction = connection.BeginTransaction(deferred: true);
        using var buffer = new MemoryStream();
        using var json = new Utf8JsonWriter(buffer);
        json.WriteStartObject();
        PrintData.WriteRefreshSettings(json, previous, includeSubreportParameters: true);
        (read ?? DataClock.At(DateTime.Now)).Write(json);
        long cells = 0;
        int tables = WriteTables(report);
        var children = PrintData.ScopedSubreports(report).ToArray();
        json.WriteStartObject("subreports");
        foreach (var group in children.GroupBy(child => child.Scope))
        {
            var child = group.First().Placement.Report!;
            if (PrintData.TableAliases(child).Length == 0) continue;

            // Keep the usual placement names unless reading them back would address
            // another design or assign the same placement twice. A scope covers all
            // placements of one design, including the ones with different names.
            var names = group.Select(c => c.Placement.SubreportName).Distinct(Names).ToArray();
            if (names.Any(name => string.IsNullOrWhiteSpace(name) || name.Trim() != name || PrintData.IsScope(name) ||
                children.Any(c => c.Scope != group.Key && PrintData.Matches(c.Placement, c.Scope, name))) ||
                group.Any(c => names.Count(name => c.Placement.IsNamed(name)) != 1))
                names = [group.Key];
            foreach (string name in names)
            {
                json.WriteStartObject(name);
                tables += WriteTables(child);
                json.WriteEndObject();
            }
        }
        json.WriteEndObject();
        json.WriteEndObject();
        json.Flush();
        if (tables == 0) throw new ArgumentException("This report has no saved table names to refresh.");
        if (buffer.Length > PrintData.MaxJsonBytes) throw TooLarge();
        transaction.Commit();
        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));

        int WriteTables(ReportDefinition definition)
        {
            // SQLite can enforce SQLITE_LIMIT_LENGTH before the JSON writer sees the row.
            try { return WriteRows(definition); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_TOOBIG)
            {
                throw TooLarge(ex);
            }
        }

        int WriteRows(ReportDefinition definition)
        {
            var pictureFields = pictures?.GetValueOrDefault(definition);
            var aliases = PrintData.TableAliases(definition);
            if (aliases.Length == 0) return 0;
            var declared = FormulaInputs.Columns(definition).ToLookup(c => c.Table, Names);
            int count = 0;
            json.WriteStartObject("tables");
            foreach (string alias in aliases)
            {
                bool used = definition.ReadsTable(alias);
                bool IsPicture(string name) => pictureFields?.Contains(alias + "." + name) == true;
                if (!used && !declared[alias].Any(c => IsPicture(c.Column))) continue;
                using var query = connection.CreateCommand();
                query.Transaction = transaction;
                query.CommandText = "SELECT 1 FROM pragma_table_list WHERE schema='main' AND type='table' AND name=$alias COLLATE NOCASE";
                query.Parameters.AddWithValue("$alias", alias);
                if (query.ExecuteScalar() == null)
                {
                    if (!used) continue;
                    throw new InvalidDataException($"The selected database needs a table named '{alias}'.");
                }
                query.CommandText = "SELECT name, type FROM pragma_table_xinfo($alias,'main') WHERE hidden=0";
                var available = new Dictionary<string, string>(Names);
                using (var fields = query.ExecuteReader())
                    while (fields.Read()) available.Add(fields.GetString(0), fields.GetString(1));
                var required = definition.Fields.OfType<DatabaseField>().Where(f => Names.Equals(f.TableName, alias)).Select(f => f.ColumnName)
                    .Concat(definition.TableLinks.Where(l => Names.Equals(l.SourceTable, alias)).Select(l => l.SourceColumn))
                    .Concat(definition.TableLinks.Where(l => Names.Equals(l.TargetTable, alias)).Select(l => l.TargetColumn))
                    .Where(name => name.Length > 0).ToHashSet(Names);
                foreach (string name in required)
                    if (used && !available.ContainsKey(name)) throw new InvalidDataException($"The selected database needs the report column '{alias}.{name}'.");
                var columns = declared[alias].Where(c => available.TryGetValue(c.Column, out var type) &&
                    (IsPicture(c.Column) || used && (required.Contains(c.Column) || !type.Contains("BLOB", StringComparison.OrdinalIgnoreCase))))
                    .DistinctBy(c => c.Column, Names).ToArray();
                if (!used && columns.Length == 0) continue;
                if (columns.Length == 0) throw new InvalidDataException($"The report has no scalar columns for '{alias}'.");
                // Qualifying every quoted name makes a missing SQLite column an error, even with DQS enabled.
                string selection = string.Join(", ", columns.Select(c => "t." + Quote(c.Column)));
                query.Parameters.Clear();
                query.CommandText = $"SELECT {selection} FROM main.{Quote(alias)} AS t";
                using var rows = query.ExecuteReader();
                count++;
                json.WriteStartArray(alias);
                while (rows.Read())
                {
                    cells += columns.Length;
                    if (cells > PrintData.MaxCells) throw TooLarge();
                    json.WriteStartObject();
                    for (int i = 0; i < columns.Length; i++)
                    {
                        var column = columns[i];
                        if (rows.GetFieldType(i) == typeof(byte[]) && !required.Contains(column.Column) && !IsPicture(column.Column)) continue;
                        json.WritePropertyName(column.Column);
                        if (rows.IsDBNull(i)) json.WriteNullValue();
                        else if (rows.GetFieldType(i) == typeof(byte[]) && IsPicture(column.Column))
                        {
                            if (rows.GetBytes(i, 0, null, 0, 0) > NativePicture.MaxSource)
                                throw new InvalidDataException($"The picture in '{alias}.{column.Column}' exceeds 4 MiB.");
                            json.WriteBase64StringValue((byte[])rows.GetValue(i));
                        }
                        else if (rows.GetFieldType(i) == typeof(byte[]))
                            throw new InvalidDataException($"The preview needs a scalar value for '{alias}.{column.Column}'.");
                        else if (column.Type == "Boolean") json.WriteBooleanValue(rows.GetBoolean(i));
                        else if (column.Type == "DateTime") json.WriteStringValue(rows.GetDateTime(i));
                        else if (rows.GetFieldType(i) == typeof(string) &&
                            column.Type is "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Decimal" or "Currency")
                        {
                            // Text with commas between groups of three digits ("1,846.96") is read as the
                            // running totals read text, on every machine; "832,23" is still not a number.
                            string text = rows.GetString(i);
                            decimal? number = PrintRunningTotals.ReadNumber(text);
                            if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal plain)) number = plain;
                            if (number is not { } value)
                                throw new InvalidDataException($"The preview needs a number for '{alias}.{column.Column}'.");
                            json.WriteNumberValue(value);
                        }
                        else JsonSerializer.Serialize(json, rows.GetValue(i));
                        if (json.BytesCommitted + json.BytesPending > PrintData.MaxJsonBytes) throw TooLarge();
                    }
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
            return count;
        }
    }

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    private static InvalidDataException TooLarge(SqliteException? cause = null) =>
        new("Choose a smaller test database. Preview data is limited to 8 MiB and two million cells.", cause);
}
