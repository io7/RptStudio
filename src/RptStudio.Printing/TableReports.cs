using System.Data;

namespace RptStudio.Printing;

/// <summary>
/// Prints an existing native report from one in-memory <see cref="DataTable"/>
/// using the flat JSON row semantics of <see cref="PrintedReport.RenderAsync"/>.
/// </summary>
public static class DataTableReport
{
    /// <summary>
    /// Renders <paramref name="template"/> from a single flat <see cref="DataTable"/>.
    /// Rows in <see cref="DataRowState.Unchanged"/>, <see cref="DataRowState.Added"/> and
    /// <see cref="DataRowState.Modified"/> states are printed in table order using their current values;
    /// <see cref="DataRowState.Deleted"/> rows are skipped. Neither <paramref name="template"/>
    /// nor <paramref name="rows"/> is mutated.
    /// </summary>
    public static async Task<PrintedReport> RenderAsync(byte[] template, DataTable rows)
    {
        ArgumentNullException.ThrowIfNull(template);
        using var data = TablePrintInput.FromTable(rows);
        PrintData.CheckInputSize(data.RootElement);
        return await PrintedReport.RenderCoreAsync(template, data.RootElement, null, declaredColumns: true);
    }
}

/// <summary>
/// Prints an existing native report from the named tables in an in-memory <see cref="DataSet"/>
/// using the report's saved table links and the <c>"tables"</c> JSON path of
/// <see cref="PrintedReport.RenderAsync"/>.
/// </summary>
public static class DataSetReport
{
    /// <summary>
    /// Renders <paramref name="template"/> from the named <see cref="DataTable"/> instances in
    /// <paramref name="data"/>, joined by the report's saved table links rather than
    /// <see cref="DataSet.Relations"/>. When the report contains data-bound subreports, tables in
    /// <paramref name="data"/> are routed to the main report and each subreport by matching saved
    /// table aliases. Active rows (<see cref="DataRowState.Unchanged"/>, <see cref="DataRowState.Added"/>
    /// and <see cref="DataRowState.Modified"/>) are printed in table order using their current (or
    /// pending proposed) values; <see cref="DataRowState.Deleted"/> rows are skipped. Neither
    /// <paramref name="template"/> nor <paramref name="data"/> is mutated.
    /// </summary>
    public static Task<PrintedReport> RenderAsync(byte[] template, DataSet data) =>
        RenderAsync(template, data, subreports: null);

    /// <summary>
    /// Renders <paramref name="template"/> from <paramref name="data"/> and optional per-subreport
    /// <see cref="DataSet"/> overrides keyed by subreport name or structural scope (for example
    /// <c>"/1"</c>), for reports whose subreports share table aliases with different rows.
    /// Neither <paramref name="template"/> nor any supplied <see cref="DataSet"/> is mutated.
    /// </summary>
    public static async Task<PrintedReport> RenderAsync(byte[] template, DataSet data, IReadOnlyDictionary<string, DataSet>? subreports)
    {
        ArgumentNullException.ThrowIfNull(template);
        var prepared = TablePrintInput.PrepareDataSet(data, subreports);
        return await PrintedReport.RenderCoreAsync(template, default, null, preparedDataSet: prepared, declaredColumns: true);
    }
}
