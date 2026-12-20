// Join order, column qualification and comparison rules adapted from Majorsilence.Crystal.Runtime
// TableJoiner v0.5.0, MIT license. Copyright (c) 2026 Peter Gill. See PRINTING-LICENSES.txt.
using System.Data;
using System.Globalization;
using Majorsilence.Crystal.Model;

namespace RptStudio.Printing;

internal static class LinkedTables
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static DataTable Join(IReadOnlyList<TableLink> links, string[] order, Dictionary<string, DataTable> tables,
        long cells, int maxRows = int.MaxValue)
    {
        var result = new DataTable { Locale = CultureInfo.InvariantCulture };
        if (order.Length == 0) return result;
        // Starting with one empty row lets the first table use the same qualified-column path.
        result.Rows.Add(result.NewRow());
        var placed = new HashSet<string>(Names);
        var pending = links.Where(l => tables.ContainsKey(l.SourceTable) && tables.ContainsKey(l.TargetTable)).ToList();
        foreach (var alias in order)
        {
            if (!placed.Add(alias)) continue;
            result = Merge(result, tables[alias], alias, [], false, false, cells, maxRows);
            bool progress;
            do
            {
                progress = false;
                foreach (var link in pending.ToArray())
                {
                    bool source = placed.Contains(link.SourceTable), target = placed.Contains(link.TargetTable);
                    if (!(source || target) || !pending.Remove(link)) continue;
                    progress = true;
                    if (source && target)
                    {
                        var both = new Columns(result, link.SourceTable + "." + link.SourceColumn,
                            result, link.TargetTable + "." + link.TargetColumn, link.Operator, true);
                        var filtered = result.Clone();
                        foreach (DataRow row in result.Rows)
                            if (both.Matches(row, row, keepNull: link.JoinType != TableJoinType.Inner)) filtered.ImportRow(row);
                        result = filtered;
                        continue;
                    }
                    string incoming = source ? link.TargetTable : link.SourceTable;
                    string attached = source ? link.SourceTable : link.TargetTable;
                    var right = tables[incoming];
                    var keys = new List<Columns>();
                    void AddKey(TableLink key, bool forward) => keys.Add(new(result,
                        attached + "." + (forward ? key.SourceColumn : key.TargetColumn), right,
                        forward ? key.TargetColumn : key.SourceColumn, key.Operator, forward));
                    AddKey(link, source);
                    bool keepLeft = KeepsLeft(link.JoinType, source), keepRight = KeepsLeft(link.JoinType, !source);
                    // Multiple field pairs between the same tables form one ON condition.
                    // Evaluate them together before deciding which outer rows need nulls.
                    foreach (var extra in pending.ToArray())
                    {
                        bool forward = Names.Equals(extra.SourceTable, attached) && Names.Equals(extra.TargetTable, incoming);
                        bool reverse = Names.Equals(extra.TargetTable, attached) && Names.Equals(extra.SourceTable, incoming);
                        if ((!forward && !reverse) || KeepsLeft(extra.JoinType, forward) != keepLeft ||
                            KeepsLeft(extra.JoinType, !forward) != keepRight) continue;
                        pending.Remove(extra);
                        AddKey(extra, forward);
                    }
                    result = Merge(result, right, incoming, keys, keepLeft, keepRight, cells, maxRows);
                    placed.Add(incoming);
                }
            } while (progress);
        }

        var bare = order.SelectMany(alias => tables[alias].Columns.Cast<DataColumn>().Select(c =>
                (Bare: c.ColumnName, Qualified: alias + "." + c.ColumnName)))
            .GroupBy(c => c.Bare, Names).Where(g => g.Count() == 1 && !result.Columns.Contains(g.Key)).ToArray();
        CheckSize(result.Rows.Count, result.Columns.Count + bare.Length, cells, maxRows);
        foreach (var group in bare)
        {
            var column = result.Columns[group.Single().Qualified]!;
            var added = result.Columns.Add(group.Key, column.DataType);
            foreach (DataRow row in result.Rows) row[added] = row[column];
        }
        return result;
    }

    private static bool KeepsLeft(TableJoinType kind, bool forward) => kind == TableJoinType.FullOuter ||
        kind == (forward ? TableJoinType.LeftOuter : TableJoinType.RightOuter);

    private sealed class Columns(DataTable left, string leftKey, DataTable right, string rightKey, LinkOperator op, bool forward)
    {
        public readonly int Left = left.Columns.IndexOf(leftKey), Right = right.Columns.IndexOf(rightKey);
        public bool Equality => op is LinkOperator.Equal or LinkOperator.Unknown;

        public bool Matches(DataRow a, DataRow b, bool keepNull = false)
        {
            if (Left < 0 || Right < 0 || a.IsNull(Left) || b.IsNull(Right)) return keepNull;
            object x = a[Left], y = b[Right];
            if (Equality || op == LinkOperator.NotEqual) return EqualsKey(x, y) == Equality;
            if (x.GetType() != y.GetType() || x is not IComparable value) return false;
            int cmp = x is string str ? Names.Compare(str, (string)y) : value.CompareTo(y);
            int sign = forward ? Math.Sign(cmp) : -Math.Sign(cmp);
            return op switch { LinkOperator.GreaterThan => sign > 0, LinkOperator.LessThan => sign < 0,
                LinkOperator.GreaterOrEqual => sign >= 0, LinkOperator.LessOrEqual => sign <= 0, _ => false };
        }
    }

    private static DataTable Merge(DataTable left, DataTable right, string alias, List<Columns> keys,
        bool keepLeft, bool keepRight, long cells, int maxRows)
    {
        var result = left.Clone();
        foreach (DataColumn col in right.Columns) result.Columns.Add(alias + "." + col.ColumnName, col.DataType);
        var equal = keys.Where(k => k.Equality).ToArray();
        var index = new Dictionary<object[], List<int>>(KeyComparer.Instance);
        if (equal.Length > 0)
            for (int i = 0; i < right.Rows.Count; i++)
            {
                var key = Key(right.Rows[i], equal, false);
                if (key == null) continue;
                if (!index.TryGetValue(key, out var matches)) index.Add(key, matches = []);
                matches.Add(i);
            }
        var other = keys.Where(k => !k.Equality).ToArray();
        var matchedRight = keepRight ? new bool[right.Rows.Count] : null;
        foreach (DataRow l in left.Rows)
        {
            bool matched = false;
            IEnumerable<int> candidates = Enumerable.Range(0, right.Rows.Count);
            if (equal.Length > 0)
            {
                var key = Key(l, equal, true);
                candidates = key != null && index.TryGetValue(key, out var hits) ? hits : [];
            }
            foreach (int i in candidates)
            {
                var r = right.Rows[i];
                if (!other.All(k => k.Matches(l, r))) continue;
                matched = true;
                if (matchedRight != null) matchedRight[i] = true;
                Append(l, r);
            }
            if (!matched && keepLeft) Append(l, null);
        }
        if (matchedRight != null)
            for (int i = 0; i < right.Rows.Count; i++)
                if (!matchedRight[i]) Append(null, right.Rows[i]);
        return result;

        void Append(DataRow? a, DataRow? b)
        {
            CheckSize(result.Rows.Count + 1, result.Columns.Count, cells, maxRows);
            var row = result.NewRow();
            if (a != null) for (int i = 0; i < left.Columns.Count; i++) row[i] = a[i];
            if (b != null) for (int i = 0; i < right.Columns.Count; i++) row[left.Columns.Count + i] = b[i];
            result.Rows.Add(row);
        }
    }

    private static object[]? Key(DataRow row, Columns[] columns, bool left)
    {
        var values = new object[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            int column = left ? columns[i].Left : columns[i].Right;
            if (column < 0 || row.IsNull(column)) return null;
            values[i] = row[column];
        }
        return values;
    }

    private static bool EqualsKey(object x, object y) => x is string a && y is string b ? Names.Equals(a,b) : x.Equals(y);

    private sealed class KeyComparer : IEqualityComparer<object[]>
    {
        public static readonly KeyComparer Instance = new();
        public bool Equals(object[]? x, object[]? y)
        {
            if (x == null || y == null || x.Length != y.Length) return false;
            for (int i = 0; i < x.Length; i++)
                if (!EqualsKey(x[i], y[i])) return false;
            return true;
        }
        public int GetHashCode(object[] values)
        {
            var hash = new HashCode();
            foreach (var v in values) hash.Add(v is string s ? Names.GetHashCode(s) : v.GetHashCode());
            return hash.ToHashCode();
        }
    }

    private static void CheckSize(int rows, int columns, long cells, int maxRows)
    {
        // A later link can filter a large intermediate join back below the row limit.
        if (rows > maxRows)
            throw new ArgumentException(FormattableString.Invariant($"Joined preview exceeds {maxRows:N0} rows. Choose fewer preview rows."));
        if ((long)rows * Math.Max(1, columns) > cells)
            throw new ArgumentException("The joined preview exceeds two million cells across all datasets. Choose fewer preview rows.");
    }
}
