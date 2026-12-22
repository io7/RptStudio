using System.Buffers.Binary;

namespace RptStudio.Core.Legacy85;

// Decides whether a decoded Crystal 8.5 cross-tab can be written as a native grid.
// One row field, one column field and one summary of a database field are carried
// over, with their grand totals. Anything else is reported and left out whole, so
// a converted grid never holds only part of the stored definition.
internal sealed class LegacyCrossTabPlan
{
    // Assign the first grid number in the new report. The group-name fields
    // pack the grid number in the high byte and the axis level in the low byte.
    internal const byte GridNumber = 1;
    internal const ushort GroupLevel = GridNumber << 8;

    // Stored row and column codes of a cross-tab group name.
    internal const int RowAxis = 2, ColumnAxis = 1;

    // Level 0 is the grand total; level 1 is the field.
    internal sealed record Level(LegacyCrossTabLevel Stored, LegacyObject? Heading, LegacyObject Label);
    internal sealed record Axis(int Field, int GroupName, Level[] Levels);
    internal sealed record Cell(LegacyCrossTabCell Stored, LegacyObject Value, int Row, int Column);

    internal required LegacyObject Grid { get; init; }
    internal required LegacyCrossTab Stored { get; init; }
    internal required Axis Rows { get; init; }
    internal required Axis Columns { get; init; }
    // Column by column, with the row changing fastest.
    internal required Cell[] Cells { get; init; }
    internal required int Summary { get; init; }
    internal required int Measure { get; init; }

    private sealed class Unsupported(string message) : Exception(message);

    private static void Require(bool supported, string problem)
    {
        if (!supported) throw new Unsupported(problem);
    }

    internal static (LegacyCrossTabPlan? Plan, string? Problem) Read(LegacyModel model)
    {
        if (model.CrossTabs.Count == 0) return default;
        if (model.CrossTabs.Count > 1) return (null, "The report has more than one cross-tab.");
        try { return (Build(model, model.CrossTabs.Values.Single()), null); }
        catch (Unsupported problem) { return (null, problem.Message); }
    }

    private static LegacyCrossTabPlan Build(LegacyModel model, LegacyCrossTab stored)
    {
        const string Layout = "Its cell layout cannot be converted.";
        var grid = model.Objects.SingleOrDefault(o => o.Id == stored.Id && o.Kind == 8);
        Require(grid != null && Placeable(grid), Layout);
        Require(model.Sections.Any(s => s.Id == grid!.Placement.Section && s.Kind == 2),
            "Only a cross-tab in the report header or footer can be converted.");

        var settings = stored.Settings;
        Require(Word(settings, 0) == 1 && Word(settings, 2) == 1 && Int(settings, 4) == 0 &&
            Size(Int(settings, 8)) && Size(Int(settings, 12)) && Coordinate(Int(settings, 16)) && Coordinate(Int(settings, 20)),
            "It uses cross-tab style settings that cannot be converted.");

        Require(stored.Rows.Length == 2 && stored.Columns.Length == 2,
            "Only one row field and one column field can be converted.");
        Require(stored.Cells.Length == 4 && stored.Cells.Distinct().Count() == 4, "Only one summary in each cell can be converted.");

        var cellObjects = model.CellObjects.ToDictionary(o => o.Id);
        var used = new HashSet<int>();
        LegacyObject Take(int id, int kind)
        {
            Require(cellObjects.TryGetValue(id, out var item) && item.Kind == kind && Placeable(item) && used.Add(id), Layout);
            return item!;
        }

        Axis ReadAxis(int[] ids, int axis)
        {
            var levels = new Level[2];
            int field = 0, groupName = 0;
            for (int i = 0; i < 2; i++)
            {
                Require(model.CrossTabLevels.TryGetValue(ids[i], out var level) && level.Grid == stored.Id &&
                    level.Cells.Length == 2, Layout);
                Require(Int(level!.Area, 0) == -1 && Enumerable.Range(0, 4).All(n => Coordinate(Int(level.Area, 4 + n * 4))),
                    "It uses row or column colors or sizes that cannot be converted.");
                Require(Zero(level.Options) && Zero(level.OtherFlags) && Zero(level.Closing),
                    "It uses row or column sorting or grouping options that cannot be converted.");

                var label = Take(level.TotalLabel, 2);
                Require(label.Paragraphs.All(p => p.Elements.All(e => e.Text != null)),
                    "A total label contains a field.");

                LegacyObject? heading = null;
                if (i == 0)
                    Require(level.Heading == 0 && level.Field == 0 && level.GroupName == 0, Layout);
                else
                {
                    Require(model.Fields.TryGetValue(level.Field, out var source) &&
                        source.Kind == MfcClass.RDDatabaseFieldDefinition && source.Type is <= 9 or 11,
                        "A row or column field is not a number, date or text database field.");
                    Require(model.Fields.TryGetValue(level.GroupName, out var name) &&
                        name.Kind == MfcClass.RDGroupNameFieldDefinition && name.Operation == axis, Layout);
                    heading = Take(level.Heading, 1);
                    Require(heading.Field == level.Field && heading.Font != null, Layout);
                    field = level.Field;
                    groupName = level.GroupName;
                }
                levels[i] = new(level, heading, label);
            }
            return new(field, groupName, levels);
        }

        var rows = ReadAxis(stored.Rows, RowAxis);
        var columns = ReadAxis(stored.Columns, ColumnAxis);

        // A cell's levels are the row and the column that list it.
        var cells = new List<Cell>(4);
        int summary = 0;
        ReadOnlySpan<byte> ordinaryFlags = [0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0];
        for (int column = 0; column < 2; column++)
        {
            for (int row = 0; row < 2; row++)
            {
                var shared = rows.Levels[row].Stored.Cells.Intersect(columns.Levels[column].Stored.Cells).ToArray();
                Require(shared.Length == 1 && stored.Cells.Contains(shared[0]) &&
                    model.CrossTabCells.TryGetValue(shared[0], out var found) && found.Grid == stored.Id &&
                    cells.All(c => c.Stored.Id != found.Id), Layout);
                var cell = model.CrossTabCells[shared[0]];
                Require(Size(Int(cell.Box, 0)) && Size(Int(cell.Box, 4)) && Word(cell.Box, 8) == 0 &&
                    Enumerable.Range(0, 4).All(n => Coordinate(Int(cell.Box, 10 + n * 4))) &&
                    cell.Flags.AsSpan().SequenceEqual(ordinaryFlags), "It uses cell settings that cannot be converted.");
                var value = Take(cell.Content, 1);
                Require(value.Font != null && value.Field != 0 && (summary == 0 || value.Field == summary),
                    "Only one summary in each cell can be converted.");
                summary = value.Field;
                cells.Add(new(cell, value, row, column));
            }
        }
        Require(used.Count == cellObjects.Count, Layout);

        Require(model.Fields.TryGetValue(summary, out var total) && total.Kind == MfcClass.RDSummaryFieldDefinition &&
            total.References is [0, var owner, _] && owner == stored.Id, Layout);
        Require(model.Fields.Values.Count(f => f.References is { Length: 3 } r && f.Kind == MfcClass.RDSummaryFieldDefinition &&
            r[1] == stored.Id) == 1, "It stores a summary that no cell shows.");
        var calculation = total!.Operation is >= 0 and <= byte.MaxValue
            ? CrossTabCalculation.Find((byte)total.Operation) : null;
        Require(calculation != null && !calculation.UsesRank && !calculation.UsesPercentile,
            "It uses a summary operation that cannot be converted.");
        int measure = total.References![2];
        Require(model.Fields.TryGetValue(measure, out var target) && target.Kind == MfcClass.RDDatabaseFieldDefinition &&
            (calculation!.Counts || target.Type <= 7 && total.Type <= 7),
            "Its summarized value is not a supported database field.");

        return new()
        {
            Grid = grid!, Stored = stored, Rows = rows, Columns = columns, Cells = [.. cells],
            Summary = summary, Measure = measure
        };
    }

    private static bool Placeable(LegacyObject o) =>
        Coordinate(o.Placement.Left) && Coordinate(o.Placement.Top) &&
        Math.Abs((long)o.Placement.Width) <= short.MaxValue && Math.Abs((long)o.Placement.Height) <= short.MaxValue;

    private static bool Coordinate(int value) => value is >= 0 and <= short.MaxValue;
    private static bool Size(int value) => value is >= 0 and <= 1_000_000;
    private static bool Zero(byte[] bytes) => bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0;
    internal static int Word(byte[] bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at));
    internal static int Int(byte[] bytes, int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
}
