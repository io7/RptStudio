using System.Text.Json;
using RptStudio.Printing;

// These names appear in request validation errors returned to both hosts.
// Keep them at file scope in the global namespace, as in the original protocol.
internal sealed record SqliteCreation(string Target, string Database, string Table, SqliteReportColumn[] Columns);
internal sealed record SqlServerCreation(string Target, SqlServerSelection Selection);
internal sealed record SqlServerPrint(SqlServerSelection Selection, JsonElement Data, JsonElement Ranges, string? File = null);
internal sealed record GridRequest(string Id, string Data, int? Measure = 0, int? FormatIndex = null, string? File = null);
internal sealed record NewClockRequest(string Scope, bool Created);
internal sealed record SuppressCheckRequest(string Id, string Formula);
internal sealed record FileCommit(string Destination, Guid StagingId, string? ExpectedHash);
internal sealed record SubreportPreviewRequest(JsonElement Data, SubreportTarget[] Path, bool SavedSelection);
