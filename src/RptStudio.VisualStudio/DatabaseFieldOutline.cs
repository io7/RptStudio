using System;
using System.Collections.Generic;
using System.Linq;

namespace RptStudio.VisualStudio;

internal static class DatabaseFieldOutline
{
    internal sealed class FieldEntry
    {
        public FieldEntry(string source, string displayName)
        {
            Source = source;
            DisplayName = displayName;
        }

        public string Source { get; }
        public string DisplayName { get; }
    }

    internal sealed class TableGroup
    {
        public TableGroup(string name, FieldEntry[] fields)
        {
            Name = name;
            Fields = fields;
        }

        public string Name { get; }
        public FieldEntry[] Fields { get; }
    }

    internal sealed class OutlineModel
    {
        public OutlineModel(TableGroup[] tables, FieldEntry[] ungrouped)
        {
            Tables = tables;
            Ungrouped = ungrouped;
        }

        public TableGroup[] Tables { get; }
        public FieldEntry[] Ungrouped { get; }
        public int TotalCount => Tables.Sum(t => t.Fields.Length) + Ungrouped.Length;
        public bool IsEmpty => TotalCount == 0;
    }

    internal static bool CanShow(bool isReadOnly, bool showingPreview, bool isLegacyArchive, bool canInsertAnySection, string[]? databaseFields) =>
        !isReadOnly && !showingPreview && !isLegacyArchive && canInsertAnySection && databaseFields is { Length: > 0 };

    internal static (string? Table, string Column) SplitSource(string source)
    {
        if (string.IsNullOrEmpty(source)) return (null, "");
        int dot = source.LastIndexOf('.');
        if (dot <= 0 || dot == source.Length - 1) return (null, source);
        return (source.Substring(0, dot), source.Substring(dot + 1));
    }

    internal static OutlineModel Build(string[]? databaseFields)
    {
        if (databaseFields is not { Length: > 0 })
            return new OutlineModel(Array.Empty<TableGroup>(), Array.Empty<FieldEntry>());

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tables = new Dictionary<string, (string Name, List<FieldEntry> Fields)>(StringComparer.OrdinalIgnoreCase);
        var ungrouped = new List<FieldEntry>();

        foreach (string source in databaseFields)
        {
            if (string.IsNullOrEmpty(source) || !seen.Add(source)) continue;
            var (table, column) = SplitSource(source);
            var entry = new FieldEntry(source, column);
            if (table == null)
            {
                ungrouped.Add(entry);
                continue;
            }
            if (!tables.TryGetValue(table, out var group))
            {
                group = (table, new List<FieldEntry>());
                tables.Add(table, group);
            }
            group.Fields.Add(entry);
        }

        var orderedTables = tables.Values
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new TableGroup(
                t.Name,
                t.Fields
                    .OrderBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(f => f.Source, StringComparer.Ordinal)
                    .ToArray()))
            .ToArray();

        var orderedUngrouped = ungrouped
            .OrderBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Source, StringComparer.Ordinal)
            .ToArray();

        return new OutlineModel(orderedTables, orderedUngrouped);
    }

    internal static int FindChoiceIndex(IReadOnlyList<(string? Kind, string Source)> choices, string? source)
    {
        if (string.IsNullOrEmpty(source)) return -1;
        for (int i = 0; i < choices.Count; i++)
        {
            if (choices[i].Kind == null && string.Equals(choices[i].Source, source, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    internal static string TableAutomationId(string tableName) => "RptStudioDatabaseTable_" + tableName;
    internal static string FieldAutomationId(string source) => "RptStudioDatabaseField_" + source;
}
