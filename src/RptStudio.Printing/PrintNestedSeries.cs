using System.Data;
using System.Globalization;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;

namespace RptStudio.Printing;

internal static class PrintNestedSeries
{
    internal sealed record Category(string Label, IReadOnlyList<(DateTime FirstDate, decimal Value)> Points);

    private const int MaxPoints = 256;

    // The first printed record of each month gives its full date to the legend.
    // Report order includes any deeper groups and detail sorts. Use the rank column
    // for category order, since the input table can still contain groups past N.
    internal static IReadOnlyList<Category>? Read(ReportDefinition report, DataTable rows, string sumField,
        IEnumerable<int> printOrder)
    {
        if (rows.Rows.Count is 0 or > 1_000_000 || report.Groups is not [var outer, var inner, ..] ||
            outer.Condition != GroupCondition.EachValue || !PrintTopN.Chooses(outer) ||
            outer.TopN is not { Bottom: false, DiscardOthers: true, Count: > 0 } top ||
            outer.SortOrder is not (GroupSortOrder.Ascending or GroupSortOrder.Descending) ||
            inner.Condition != GroupCondition.Monthly || inner.SortOrder != GroupSortOrder.Ascending ||
            PrintGroupNames.Description(inner) != null || report.Groups.Skip(1).Any(g => g.TopN != null) ||
            report.Groups.Any(g => PrintGroupOrders.For(g) != null || g.SortOrderFormula != null ||
                g.SortOrder == GroupSortOrder.Specified)) return null;

        var rank = Column(rows, RdlConverter.TopNRankField(outer.Level));
        var key = Source(report, rows, PrintGroupOrders.Qualified(outer));
        var date = Source(report, rows, PrintGroupOrders.Qualified(inner));
        var amount = Source(report, rows, sumField);
        if (rank?.DataType != typeof(int) || key == null || date?.DataType != typeof(DateTime) || amount == null ||
            !Numeric(amount.DataType) || key.DataType != typeof(string) && !Numeric(key.DataType)) return null;

        var caption = PrintGroupNames.DescriptionField(outer) is { } field ? Source(report, rows, field) : key;
        if (caption?.DataType != typeof(string)) return null;

        // The rank already includes the engine's tie break. Two different keys can
        // have the same caption. Deeper groups contribute every joined record.
        var groups = new SortedDictionary<int, (object Key, string Label, SortedDictionary<DateTime, (DateTime FirstDate, decimal Value)> Months)>();
        var keys = new HashSet<object>();
        int points = 0, highest = 0;
        foreach (int index in printOrder)
        {
            var row = rows.Rows[index];
            if (row.RowState == DataRowState.Deleted || row[rank] is not int position || position <= 0) return null;
            highest = Math.Max(highest, position);
            if (position > top.Count) continue;
            object id = row[key];
            if (row.HasErrors || id is DBNull || id is double d && !double.IsFinite(d) || id is float f && !float.IsFinite(f) ||
                row[caption] is not string label || label.Length > 256 || string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl) ||
                row[date] is not DateTime day || row[amount] is DBNull) return null;
            if (!groups.TryGetValue(position, out var group))
            {
                if (!keys.Add(id)) return null;
                group = (id, label, new());
                groups.Add(position, group);
            }
            else if (!group.Key.Equals(id) || group.Label != label) return null;

            var month = new DateTime(day.Year, day.Month, 1);
            if (!group.Months.TryGetValue(month, out var point))
            {
                if (++points > MaxPoints) return null;
                point = (day, 0m);
            }
            try { group.Months[month] = (point.FirstDate, point.Value + Convert.ToDecimal(row[amount], CultureInfo.InvariantCulture)); }
            catch (OverflowException) { return null; }
        }

        // Missing ranks leave the order unverified. A logarithmic column needs
        // a positive total even when some of its individual records are credits.
        if (groups.Count == 0 || groups.Count != Math.Min(highest, top.Count) ||
            groups.Values.Any(g => g.Months.Values.Any(v => v.Value <= 0))) return null;
        return groups.Values.Select(g => new Category(g.Label, g.Months.Values.ToArray())).ToArray();
    }

    private static bool Numeric(Type type) => type == typeof(decimal) || type == typeof(double) || type == typeof(float) ||
        type == typeof(long) || type == typeof(int) || type == typeof(short) || type == typeof(byte);

    private static DataColumn? Column(DataTable rows, string name) => rows.Columns.Cast<DataColumn>()
        .Where(c => c.ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [var column] ? column : null;

    private static DataColumn? Source(ReportDefinition report, DataTable rows, string name)
    {
        if (name.LastIndexOf('.') <= 0 || name.EndsWith('.') || name[0] is '@' or '#' or '?' or '%') return null;
        var fields = report.Fields.OfType<DatabaseField>().Where(f =>
            name.Equals(f.TableName + "." + f.ColumnName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (fields is [{ TimeOnly: false }]) return Column(rows, name);
        if (fields.Length != 0 || PlacedFieldBindings.PhysicalField(report, name) is not { TimeOnly: false } physical) return null;
        return Column(rows, physical.TableName + "." + physical.ColumnName);
    }
}
