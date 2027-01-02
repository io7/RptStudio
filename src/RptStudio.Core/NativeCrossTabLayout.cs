using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

/// <summary>A new cross-tab: its row and column fields, outermost first, and one summarized database field.</summary>
public sealed record NewCrossTab(string Scope, int Section, string Name, int Left, int Top,
    IReadOnlyList<string> Rows, IReadOnlyList<string> Columns, string Summarized)
{
    /// <summary>A calculation from the Cross-Tab Expert that takes no rank or percentile.</summary>
    public string Function { get; init; } = "Sum";
}

// A cross-tab that RptStudio writes from its definition alone, with default formats throughout.
//
// The records follow the grids saved on disk. An axis has one band per level: level 0 is the
// total, level k groups by the k-th field. Level k binds the generated group name "Row #k Name"
// (or "Column #k Name") and the order formula "Row #n Order", where n is one more than
// (grid number << 8) | (k - 1). Its group-name entry stores the axis (2 rows, 1 columns) and the
// same word. The archived B1Budget_M sample (two column levels) and the SP40 upgrade NF04 (one per
// axis) store every level's area, header field and total label in section coordinates with a
// 100-twip margin. A cell exists for each pairing of a row level with a column level.
//
// RptStudio edits the levels of such a grid by writing it again, so a grid qualifies only while its
// records and its own field-pool entries are exactly what this writer produces.
internal sealed class NativeCrossTabLayout
{
    internal const int MaxLevels = 4;
    private const int Margin = 100, HeaderWidth = 1500, HeaderHeight = 440, CellWidth = 1400, CellHeight = 440;
    private const byte RowAxis = 2, ColumnAxis = 1;
    private static readonly byte[] NoField = [..String(""), 0, ..UInt16(ushort.MaxValue)];

    internal sealed record Level(NativeGroupField Field, int OrderSlot, int NameSlot);
    internal sealed record Summary(NativeDatabaseFields.Field Field, CrossTabCalculation Calculation, int Parameter, int Slot,
        int? PercentageSlot = null);
    internal sealed record Plan(string Name, int Left, int Top, int Grid, CrossTabOptions Options,
        IReadOnlyList<Level> Rows, IReadOnlyList<Level> Columns, Summary Value)
    {
        public int RowHeight => Value.PercentageSlot == null ? CellHeight : 2 * CellHeight - 2 * Margin;
    }

    private readonly ReportDefinitionPart part;
    private readonly ControlRecord control;
    private readonly Plan plan;
    private readonly NativeGroupField[] choices;

    private NativeCrossTabLayout(ReportDefinitionPart part, ControlRecord control, Plan plan, NativeGroupField[] choices) =>
        (this.part, this.control, this.plan, this.choices) = (part, control, plan, choices);

    internal IReadOnlyList<string> Rows => plan.Rows.Select(l => l.Field.Source).ToArray();
    internal IReadOnlyList<string> Columns => plan.Columns.Select(l => l.Field.Source).ToArray();

    internal static string Caption(bool row, int index) =>
        (row ? "Row" : "Column") + " #" + (index + 1).ToString(CultureInfo.InvariantCulture) + " Name";

    internal static string OrderName(bool row, int grid, int index) =>
        (row ? "Row" : "Column") + " #" + ((grid << 8 | index) + 1).ToString(CultureInfo.InvariantCulture) + " Order";

    // The fields a level can group by: declared database text, whole number, number and date fields
    // whose print names are unique. Formula and parameter levels stay with Crystal-made grids.
    private static NativeGroupField[] Choices(ReportDefinitionPart part) =>
        Printable(part).Where(f => f.NativeType is { Type: 11, Width: > 0, ByteLength: > 0 } or { Type: 4, Width: 4, ByteLength: 4 } or
                { Type: 6, Width: 8, ByteLength: 8 } or { Type: 9, Width: 4, ByteLength: 4 } && f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0)
            .Select(f => NativeGroupField.Database(f) with { Intervals = [] }).ToArray();

    internal static string PrintName(string column)
    {
        string name = Regex.Replace(column, "[^A-Za-z0-9_]", "_", RegexOptions.CultureInvariant);
        return name.Length > 0 && char.IsDigit(name[0]) ? "_" + name : name;
    }

    // Print names a database field by its column alone, with every character other than an ASCII letter,
    // digit or underscore made an underscore, and keeps one field per name. A grid may use only a field
    // that has its print name to itself among all the report's declared columns, pictures and columns
    // that RptStudio does not edit included: "Area-ID" and "Area_ID", or Orders.Amount and Refunds.Amount,
    // would share one value. A column that starts with a field prefix (@, ?, # or %) is left out, as
    // print reads such a name as a formula, parameter, running total or other field, and so is a table
    // or column name with a period, as print and preview split a field's name at its periods.
    internal static NativeDatabaseFields.Field[] Printable(ReportDefinitionPart part, bool includeNew = false)
    {
        static string Column(string source) => source[(source.LastIndexOf('.') + 1)..];
        var unique = part.DatabaseFields.Columns.GroupBy(PrintName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fields = includeNew ? part.DatabaseFields.Sources.Select(part.DatabaseFields.Resolve) : part.DatabaseFields.Declared;
        return fields.Where(f => f.Source.Count(c => c == '.') == 1 &&
                unique.Contains(PrintName(Column(f.Source))) &&
                Column(f.Source) is [not ('@' or '?' or '#' or '%'), ..] && TextRecord.IsSupported(f.Source))
            .OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The names of the report's formulas, leaving out the entries at the given slots: those the formula
    // reader read, and those read from the field list entries, so that a formula the editors cannot
    // read still counts.
    private static HashSet<string> FormulaNames(ReportDefinitionPart part, IEnumerable<int> except)
    {
        var skip = except.ToHashSet();
        var names = part.Formulas.Concat(part.CustomFunctions).OfType<NativeFormula>().Where(f => !skip.Contains(f.Ordinal))
            .Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (NativeFieldPool.Locate(part.Payload, part.Records) is not { } pool) return names;
        var entries = pool.Entries(NativeFieldPool.Formula);
        for (int i = 0; i < entries.Count; i++)
            if (!skip.Contains(i) && NativeDatabaseFields.Nested(entries[i].Data, 118, out var body) &&
                NativeDatabaseFields.Nested(body, 113, out var value) && new TslvRecord { Data = value }.ReadMutf8String(0, out _) is { } name)
                names.Add(name.TrimStart('@'));
        return names;
    }

    // A new grid needs a field list it can extend and at least one field for its levels. A grid made by
    // Crystal edits its axes only while it is the report's only grid, so every grid already in the
    // report must be one that this writer made.
    internal static CrossTabInsertFields? InsertFields(ReportDefinitionPart part, IEnumerable<LayoutSection> sections)
    {
        if (NativeFieldPool.Locate(part.Payload, part.Records) is not { } pool || !pool.Consistent(NativeFieldPool.Formula) ||
            !pool.Consistent(NativeFieldPool.Summary) || !pool.Consistent(NativeFieldPool.GroupName)) return null;
        if (!OnlyOwnGrids(part, sections)) return null;
        var levels = Choices(part).Select(c => c.Source).ToArray();
        if (levels.Length < 2) return null;
        var printable = Printable(part);
        var counted = printable.Select(f => f.Source).ToArray();
        // Both insert dialogs select the first measure. Keep existing Number defaults ahead of integer IDs.
        var numbers = printable.Where(f => Numeric(f.NativeType)).OrderBy(f => f.NativeType!.Type == 4)
            .Select(f => f.Source).ToArray();
        return new(levels, numbers, counted);
    }

    private static bool OnlyOwnGrids(ReportDefinitionPart part, IEnumerable<LayoutSection> sections) =>
        sections.SelectMany(s => s.Objects).Count(o => o.CrossTab is { } grid && o.FormatIndex is int index &&
            Read(part, index, grid) != null) ==
        part.Records.Count(r => r.Tag == 185);

    private static NativeGroupField[] Resolve(NativeGroupField[] choices, IReadOnlyList<string> rows, IReadOnlyList<string> columns,
        out NativeGroupField[] columnFields)
    {
        if (rows.Count is < 1 or > MaxLevels || columns.Count is < 1 or > MaxLevels)
            throw new ArgumentException("Choose one to four row fields and one to four column fields.");
        NativeGroupField Find(string source) => choices.FirstOrDefault(c => c.Source.Equals(source, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Choose a text, number or date database field for each cross-tab level. '{source}' is not one.");
        var rowFields = rows.Select(Find).ToArray();
        columnFields = columns.Select(Find).ToArray();
        if (rowFields.Concat(columnFields).Select(f => f.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Count + columns.Count)
            throw new ArgumentException("Use each field for one cross-tab level only.");
        return rowFields;
    }

    internal static byte[] Insert(ReportDefinitionPart part, ReportLayout layout, NewCrossTab request)
    {
        if (!OnlyOwnGrids(part, layout.Sections))
            throw new ArgumentException("This report already has a cross-tab from Crystal Reports. Add the new cross-tab in a report without one.");
        if ((uint)request.Section >= layout.Sections.Count ||
            layout.Sections[request.Section].Name is not ("Report header" or "Report footer") ||
            !part.WritableSections.TryGetValue(layout.Sections[request.Section].FileIndex, out var section))
            throw new ArgumentException("Place a cross-tab in a report header or report footer.");
        var rows = Resolve(Choices(part), request.Rows, request.Columns, out var columns);
        var calculation = CrossTabCalculation.Find(request.Function) is { UsesRank: false, UsesPercentile: false } found ? found
            : throw new ArgumentException(CrossTabCalculation.Refusal(request.Function, "Choose a cross-tab calculation without a rank or percentile."));
        var measure = Measure(part, request.Summarized, calculation);
        if (NativeFieldPool.Locate(part.Payload, part.Records) is not { } pool ||
            !pool.Consistent(NativeFieldPool.Formula) || !pool.Consistent(NativeFieldPool.Summary) ||
            !pool.Consistent(NativeFieldPool.GroupName))
            throw new ArgumentException("This report's field list does not accept a cross-tab.");
        int end = part.Records.FindIndex(r => r.Tag == 112);
        if (part.Records[end].StreamOffset >= section.Header)
            throw new ArgumentException("This report's field list does not accept a cross-tab.");

        int formulas = pool.Count(NativeFieldPool.Formula), names = pool.Count(NativeFieldPool.GroupName);
        var plan = new Plan(request.Name, request.Left, request.Top, FreeGridNumber(part), new(true, true, true),
            rows.Select((f, i) => new Level(f, formulas + i, names + i)).ToArray(),
            columns.Select((f, i) => new Level(f, formulas + rows.Length + i, names + rows.Length + i)).ToArray(),
            new(measure, calculation, 0, pool.Count(NativeFieldPool.Summary)));
        var (records, bounds) = Records(plan);
        var placed = new NewControl(request.Scope, request.Section, "Cross-tab", request.Name, bounds);
        // The field list precedes the sections, so its offsets survive the section edit.
        byte[] payload = section.AddGrid(part, placed, records);
        var appends = PoolEntries(plan).Select(e => (e.Kind, e.Frame));
        return NativeFieldPool.Locate(payload, part.Records)!.Edit([], appends);
    }

    // As in NativeGroupRecords.Summary, tag 126 references the original Int32 slot but
    // declares the aggregate as Number. Only the counts need an Int32 result.
    private static bool Numeric(NativeDatabaseFields.StorageType? type) =>
        type is { Type: 4, Width: 4, ByteLength: 4 } or { Type: 6, Width: 8, ByteLength: 8 };

    private static NativeDatabaseFields.Field Measure(ReportDefinitionPart part, string source, CrossTabCalculation calculation)
    {
        var measure = Printable(part).FirstOrDefault(f => string.Equals(f.Source, source, StringComparison.OrdinalIgnoreCase));
        if (measure?.NativeType is not { } type || !calculation.Counts && !Numeric(type))
            throw new ArgumentException("Summarize a number field, or count any database field.");
        return measure;
    }

    // The grid number names the grid in its summaries and generated groups. Avoid any number that a
    // grid, chart or OLAP grid of this report already uses; only the one-byte form is known.
    private static int FreeGridNumber(ReportDefinitionPart part)
    {
        var used = new HashSet<int>();
        if (NativeFieldPool.Locate(part.Payload, part.Records) is { } pool)
        {
            foreach (var entry in pool.Entries(NativeFieldPool.GroupName))
                if (entry.Data.Length >= 8 && entry.Data[^8] != 0) used.Add(entry.Data[^7]);
            foreach (var entry in pool.Entries(NativeFieldPool.Summary))
                if (entry.Data.Length >= 4 && entry.Data[^4] == 0 && entry.Data[^3] == 0) used.Add(entry.Data[^1] | entry.Data[^2] << 8);
        }
        foreach (var grid in part.Records.Where(r => r.Tag == 185))
            if (GridHeader(grid) is { } header) used.Add(header.Grid);
        // The order formulas are named after the grid number. A formula of that name would then be listed twice.
        var formulas = FormulaNames(part, []);
        for (int number = 1; number < 128; number++)
            if (!used.Contains(number) && !Enumerable.Range(0, MaxLevels + 1)
                    .Any(index => formulas.Contains(OrderName(true, number, index)) || formulas.Contains(OrderName(false, number, index))))
                return number;
        throw new ArgumentException("This report has no free cross-tab number.");
    }

    private sealed record Header(string Name, int Width, int Height, int Left, int Top, int Grid, bool ShowGrid);

    private static Header? GridHeader(TslvRecord grid)
    {
        if (!NativeDatabaseFields.Nested(grid.Data, 184, out var frame) ||
            !NativeDatabaseFields.Nested(frame, 158, out var header) || frame.Length != 8 + header.Length + 53 || header.Length < 21) return null;
        var wrapper = new TslvRecord { Data = header };
        if (wrapper.ReadMutf8String(16, out _) is not { } name) return null;
        var rest = frame.AsSpan(8 + header.Length);
        if (rest[21] != 0 || rest[20] is 0 or >= 0x80) return null;
        return new(name, BinaryPrimitives.ReadInt32BigEndian(header), BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4)),
            BinaryPrimitives.ReadUInt16BigEndian(rest[16..]), BinaryPrimitives.ReadUInt16BigEndian(rest[18..]), rest[20],
            BinaryPrimitives.ReadUInt16BigEndian(rest[2..]) != 0);
    }

    private static IEnumerable<(NativeFieldPool.Kind Kind, int Slot, byte[] Frame)> PoolEntries(Plan plan)
    {
        // Rows first, as in the upgraded grids: order formulas, the summary, then the group names.
        foreach (var (level, row, index) in Levels(plan))
            yield return (NativeFieldPool.Formula, level.OrderSlot, NativeGroupRecords.OrderFormula(level.Field, OrderName(row, plan.Grid, index)));
        yield return (NativeFieldPool.Summary, plan.Value.Slot, SummaryEntry(plan, false));
        if (plan.Value.PercentageSlot is int slot)
            yield return (NativeFieldPool.Summary, slot, SummaryEntry(plan, true));
        foreach (var (level, row, index) in Levels(plan))
            yield return (NativeFieldPool.GroupName, level.NameSlot,
                NativeGroupRecords.NameField(level.Field, plan.Grid << 8 | index, row ? RowAxis : ColumnAxis));
    }

    private static IEnumerable<(Level Level, bool Row, int Index)> Levels(Plan plan) =>
        plan.Rows.Select((l, i) => (l, true, i)).Concat(plan.Columns.Select((l, i) => (l, false, i)));

    private static byte[] SummaryEntry(Plan plan, bool percentage)
    {
        var value = plan.Value;
        NativeDatabaseFields.StorageType result = percentage ? new(7, 8, 8) :
            value.Calculation.Counts ? new(4, 4, 4) : new(6, 8, 8);
        var definition = new NativeSummaryDefinition("", value.Calculation.Code, value.Parameter,
            NativeSummaryDefinition.Reference.Database(value.Field), new("", 0, ushort.MaxValue)) { ColumnPercentage = percentage };
        // A grid summary names its grid in the trailing word.
        return Frame(127, [..definition.Encode(result), ..UInt16(0), ..UInt16(plan.Grid)]);
    }

    // The layout in section twips. Columns run from the innermost level (the data) out to the total;
    // rows run from the data down to the total.
    private static (int Width, int Height) Size(Plan plan) =>
        (plan.Rows.Count * HeaderWidth + (plan.Columns.Count + 1) * CellWidth,
            plan.Columns.Count * HeaderHeight + (plan.Rows.Count + 1) * plan.RowHeight);

    private static bool Fits(int left, int top, int width, int height) =>
        left >= 0 && top >= 0 && left + width <= short.MaxValue && top + height <= short.MaxValue;

    private static (byte[] Records, ObjectBounds Bounds) Records(Plan plan)
    {
        int rows = plan.Rows.Count, columns = plan.Columns.Count;
        int rowHeaders = rows * HeaderWidth, columnHeaders = columns * HeaderHeight;
        var (width, height) = Size(plan);
        if (!Fits(plan.Left, plan.Top, width, height))
            throw new ArgumentException("Place the cross-tab so that it ends within 32,767 twips.");
        int X(int level) => plan.Left + rowHeaders + (columns - level) * CellWidth;
        int Y(int level) => plan.Top + columnHeaders + (rows - level) * plan.RowHeight;
        var bounds = new ObjectBounds(plan.Left, plan.Top, width, height);

        using var output = new MemoryStream();
        var (header, position) = Geometry(new NewControl("", 0, "Cross-tab", plan.Name, bounds));
        byte grid = (byte)(plan.Options.ShowGrid ? 1 : 0);
        byte[] definition = Frame(184, [
            ..header, 0, grid, 0, grid, ..Int32(0), ..Int32(columnHeaders), ..Int32(rowHeaders),
            ..UInt16(plan.Left), ..UInt16(plan.Top), (byte)plan.Grid, 0,
            // The defaults of a new grid, then its level and cell counts.
            0x01, ..new byte[6], ..UInt16(columns + 1), ..UInt16(rows + 1), ..UInt16((rows + 1) * (columns + 1)), ..new byte[8],
            ..UInt16(720), ..Int32(0), ..UInt16(180), ..UInt16(0x7ff8)]);
        output.Write(Frame(185, [..definition, 0, (byte)(plan.Options.ColumnGrandTotals ? 0 : 1), 0,
            (byte)(plan.Options.RowGrandTotals ? 0 : 1), ..Int32(-1), ..Int32(-1), ..new byte[12], ..Int32(1), ..new byte[3]]));
        output.Write(position);
        output.Write(DefaultFormatAndBorder);
        // The twenty grid lines. The first sixteen are drawn by default.
        output.Write(Frame(323, UInt16(20)));
        for (int i = 0; i < 20; i++)
            output.Write(Frame(325, [..Int32(0), 1, ..new byte[5], (byte)(i < 16 ? 1 : 0)]));
        output.Write(Frame(324, []));

        int allRows = (rows + 1) * plan.RowHeight, allColumns = (columns + 1) * CellWidth;
        for (int k = 0; k <= columns; k++)
        {
            var level = k == 0 ? null : plan.Columns[k - 1];
            int top = plan.Top + (k == 0 ? 0 : k - 1) * HeaderHeight;
            var label = new ObjectBounds(X(k) + Margin, k < columns ? plan.Top + k * HeaderHeight + Margin : Y(rows) + Margin,
                CellWidth - 2 * Margin, k < columns ? (columns - k) * HeaderHeight - 2 * Margin : plan.RowHeight - 2 * Margin);
            Band(206, 204, level, false, k, new(X(k), Y(rows), CellWidth, allRows), label.Width,
                k < columns ? label.Height : -2 * Margin,
                level == null ? null : new ObjectBounds(X(columns) + Margin, top + Margin,
                    X(k - 1) - X(columns) - 2 * Margin, HeaderHeight - 2 * Margin), label);
        }
        for (int k = 0; k <= rows; k++)
        {
            var level = k == 0 ? null : plan.Rows[k - 1];
            int left = plan.Left + (k == 0 ? 0 : k - 1) * HeaderWidth;
            var label = new ObjectBounds(k < rows ? plan.Left + k * HeaderWidth + Margin : X(columns) + Margin, Y(k) + Margin,
                k < rows ? (rows - k) * HeaderWidth - 2 * Margin : CellWidth - 2 * Margin, plan.RowHeight - 2 * Margin);
            Band(210, 205, level, true, k, new(X(columns), Y(k), allColumns, plan.RowHeight),
                k < rows ? label.Width : -2 * Margin, label.Height,
                level == null ? null : new ObjectBounds(left + Margin, Y(rows) + Margin,
                    HeaderWidth - 2 * Margin, Y(k - 1) - Y(rows) - 2 * Margin), label);
        }
        for (int r = 0; r <= rows; r++)
        for (int c = 0; c <= columns; c++)
        {
            output.Write(Frame(215, Frame(214, [..Int32(Margin), ..Int32(Margin),
                ..UInt16(X(c)), ..UInt16(Y(r)), ..UInt16(CellWidth), ..UInt16(plan.RowHeight), ..UInt16(r), ..UInt16(c)])));
            var value = plan.Value;
            int count = value.PercentageSlot == null ? 1 : 2;
            output.Write(Frame(219, [..new byte[8], ..UInt16(count), ..UInt16(count), ..UInt16(1), 0]));
            var first = new ObjectBounds(X(c) + Margin, Y(r) + Margin, CellWidth - 2 * Margin, CellHeight - 2 * Margin);
            string caption = value.Calculation.Caption(value.Field.Source, value.Parameter);
            output.Write(Cell(first, caption, 2, value.Slot));
            if (value.PercentageSlot is int slot)
                output.Write(Cell(first with { Top = first.Top + first.Height }, "Percentage of " + caption, 2, slot, percentage: true));
            output.Write(Frame(220, []));
            output.Write(Frame(216, []));
        }
        output.Write(Frame(382, Int32(0)));
        output.Write(Frame(383, []));
        output.Write(Frame(186, []));
        return (output.ToArray(), bounds);

        void Band(int tag, int inner, Level? level, bool row, int k, ObjectBounds area, int labelWidth, int labelHeight,
            ObjectBounds? heading, ObjectBounds label)
        {
            byte[] details = Frame(203, [..Int32(-1), ..UInt16(area.Width), ..UInt16(area.Height), ..UInt16(area.Left), ..UInt16(area.Top),
                ..Int32(labelWidth), ..Int32(labelHeight), ..UInt16(1), ..UInt16(0), (byte)(level == null ? 0 : 1), 0, 1,
                ..String(level?.Field.Source ?? "")]);
            output.Write(Frame(tag, [..Frame(inner, details), 0, 0]));
            output.Write(Frame(223, []));
            string caption = level == null ? "" : Caption(row, k - 1);
            output.Write(Condition(level, caption, level == null ? "" : "@" + OrderName(row, plan.Grid, k - 1)));
            output.Write(Frame(230, []));
            output.Write(Frame(224, []));
            if (level != null) output.Write(Cell(heading!, caption, 4, level.NameSlot));
            output.Write(Text(label, "Total"));
            output.Write(Frame(tag + 1, []));
        }
    }

    // A grid level uses the ordinary group condition: ascending, every value, with the two words of a
    // native grid after the first "Others".
    private static byte[] Condition(Level? level, string caption, string order) => Frame(229, [
        ..(level == null ? NoField : Reference(level.Field.Source, level.Field.Pool, level.Field.Slot)), 0, 0, 0,
        ..String("Others"), ..UInt16(0), ..UInt16(1), ..String("Others"),
        ..(level == null ? NoField : Reference(caption, 4, level.NameSlot)),
        ..(level == null ? NoField : Reference(order, 1, level.OrderSlot)),
        ..UInt16(ushort.MaxValue), ..new byte[10],
        ..NoField, ..UInt16(0), ..NoField, ..NoField,
        0, ..new byte[8], ..UInt16(0), ..UInt16(0),
        ..NoField, ..UInt16(0), ..NoField,
        ..new byte[13]]);

    private static byte[] Reference(string name, byte pool, int slot) => [..String(name), pool, ..UInt16(slot)];

    // Cell objects are the section templates in their own wrapper: 161/162 for a field, 167/168 for text.
    private static byte[] Cell(ObjectBounds bounds, string reference, byte pool, int slot, bool percentage = false) =>
        Wrap(Write(new NewControl("", 0, "Field", "", bounds), new NativeDatabaseFields.Field(reference, slot), pool, percentage), 159, 161);

    private static byte[] Text(ObjectBounds bounds, string caption) =>
        Wrap(Write(new NewControl("", 0, "Text", "", bounds, caption)), 165, 167);

    private static byte[] Wrap(byte[] placed, int opening, int wrapper)
    {
        var records = TslvReader.ReadAll(placed);
        if (records is not [{ } first, .., { } last] || first.Tag != opening || last.Tag != opening + 1 || last.Data.Length != 0)
            throw new InvalidOperationException("Unexpected object template.");
        int close = records[^1].StreamOffset;
        int afterFirst = records[1].StreamOffset;
        return [..Frame(wrapper, placed.AsSpan(0, afterFirst).ToArray()), ..placed.AsSpan(afterFirst, close - afterFirst), ..Frame(wrapper + 1, [])];
    }

    /// <summary>The grid at this control, when its records and its own field entries are exactly this writer's.</summary>
    internal static NativeCrossTabLayout? Read(ReportDefinitionPart part, int controlIndex, CrossTabDefinition? grid)
    {
        if (grid is not { HasStoredSummaries: true, SummaryError: null, Measures.Count: 1 or 2 } ||
            grid.Rows.Count is < 1 or > MaxLevels || grid.Columns.Count is < 1 or > MaxLevels ||
            (uint)controlIndex >= part.Controls.Count) return null;
        var control = part.Controls[controlIndex];
        var records = part.Records;
        if (control.Kind != "Cross-tab" || records[control.Start] is not { Tag: 185, Schema: 0x700 } start ||
            part.Payload[start.StreamOffset] != 0xf8 || records[control.End].Tag != 186 ||
            !part.WritableSections.ContainsKey(control.Section) ||
            GridHeader(start) is not { } header || NativeDatabaseFields.Nested(start.Data, 184, out var frame) is false ||
            start.Data.Length < 8 + frame.Length + 4 ||
            NativeFieldPool.Locate(part.Payload, part.Records) is not { } pool || !pool.Consistent(NativeFieldPool.Formula) ||
            !pool.Consistent(NativeFieldPool.Summary) || !pool.Consistent(NativeFieldPool.GroupName) ||
            start.Data.Length < 8 + frame.Length + 4) return null;
        var totals = start.Data.AsSpan(8 + frame.Length, 4);
        var options = new CrossTabOptions(header.ShowGrid, totals[3] == 0, totals[1] == 0);

        var choices = Choices(part);
        var rows = new List<Level>();
        var columns = new List<Level>();
        for (int i = control.Start + 1; i < control.End; i++)
        {
            var record = records[i];
            if (record.Tag != 229) continue;
            int at = 0;
            var data = record.Data;
            if (NativeSummaryDefinition.ReadReference(data, ref at) is not { } field) return null;
            if (field.Name.Length == 0) continue;
            at += 3;
            if (!Skip("Others") || at + 4 > data.Length) return null;
            at += 4;
            if (!Skip("Others") || NativeSummaryDefinition.ReadReference(data, ref at) is not { Pool: 4 } name ||
                NativeSummaryDefinition.ReadReference(data, ref at) is not { Pool: 1 } order) return null;
            bool row = records.FindLastIndex(i, i - control.Start, r => r.Tag is 206 or 210) is int band and >= 0 && records[band].Tag == 210;
            var choice = choices.FirstOrDefault(c => c.Source == field.Name && c.Pool == field.Pool && c.Slot == field.Slot);
            if (choice == null) return null;
            (row ? rows : columns).Add(new(choice, order.Slot, name.Slot));

            bool Skip(string text)
            {
                if (NativeSummaryDefinition.ReadReference(data, ref at) is not { } value || value.Name != text) return false;
                at -= 3;
                return true;
            }
        }
        if (!rows.Select(r => r.Field.Source).SequenceEqual(grid.Rows.Select(r => r.Field)) ||
            !columns.Select(c => c.Field.Source).SequenceEqual(grid.Columns.Select(c => c.Field))) return null;

        var slots = part.Controls.Where(c => c.GridId == control.Id && c.GridField is { Pool: 2 }).Select(c => c.GridField!.Value.Slot)
            .Distinct().ToArray();
        var entries = pool.Entries(NativeFieldPool.Summary);
        if (slots.Length != grid.Measures.Count || slots is not [int slot, ..] || (uint)slot >= entries.Count ||
            slots.Length == 2 && !NativeCrossTabPair.Matches(grid) ||
            !NativeDatabaseFields.Nested(entries[slot].Data, 126, out var body) || NativeSummaryDefinition.Read(body) is not { } summary ||
            CrossTabCalculation.Find(summary.Operation) is not { } calculation ||
            part.DatabaseFields.FindDeclared(summary.Summarized.Name) is not { } measure || measure.Slot != summary.Summarized.Slot) return null;

        var plan = new Plan(header.Name, header.Left, header.Top, header.Grid, options, rows, columns,
            new(measure, calculation, summary.Parameter, slot, slots.Length == 2 ? slots[1] : null));
        if (header.Name.Length == 0 || header.Name != control.Name) return null;
        // Compare the size first: Records refuses a grid that would end past the coordinate limit, and
        // this runs for every grid in a report that is opened.
        var (width, height) = Size(plan);
        if (width != header.Width || height != header.Height || !Fits(header.Left, header.Top, width, height)) return null;
        var (expected, bounds) = Records(plan);
        int from = start.StreamOffset, to = NativeFieldPool.EndOf(records, records[control.End]);
        if (bounds.Width != header.Width || bounds.Height != header.Height ||
            !part.Payload.AsSpan(from, to - from).SequenceEqual(expected)) return null;
        foreach (var (kind, index, entry) in PoolEntries(plan))
        {
            var stored = pool.Entries(kind);
            if ((uint)index >= stored.Count) return null;
            int at = stored[index].StreamOffset;
            if (!part.Payload.AsSpan(at, NativeFieldPool.EndOf(records, stored[index]) - at).SequenceEqual(entry)) return null;
        }
        return new(part, control, plan, choices);
    }

    // Not "SummaryOperation{n}": both editors pair that key with rank and percentile rows, which this grid has no use for.
    internal const string OperationKey = "SummaryCalculation", FieldKey = "SummarizedField";
    private const string Pair = "SumAndColumnPercentage";

    internal IEnumerable<FormatProperty> Properties()
    {
        var options = choices.Select(c => new FormatChoice(c.Source, c.Source)).ToArray();
        var measures = Printable(part).Select(f => new FormatChoice(f.Source, f.Source)).ToArray();
        yield return new(FieldKey, "Cross-Tab", "Summarized field", plan.Value.Field.Source, "choice", measures, null, null, null);
        yield return new(OperationKey, "Cross-Tab", "Calculation", plan.Value.PercentageSlot == null ? plan.Value.Calculation.Function : Pair, "choice",
            CrossTabCalculation.Choices.Where(c => CrossTabCalculation.Find(c.Value) is { UsesRank: false, UsesPercentile: false })
                .Append(new FormatChoice(Pair, "Sum and % of column total")).ToArray(),
            null, null, null);
        var optional = options.Prepend(new FormatChoice("", "(none)")).ToArray();
        foreach (var (key, label, fields) in new[] { ("RowLevel", "Row field", plan.Rows), ("ColumnLevel", "Column field", plan.Columns) })
            for (int i = 0; i < Math.Min(fields.Count + 1, MaxLevels); i++)
            {
                string number = (i + 1).ToString(CultureInfo.InvariantCulture);
                yield return new(key + number, "Cross-Tab", label + " " + number, i < fields.Count ? fields[i].Field.Source : "", "choice",
                    i == 0 ? options : optional, null, null, null);
            }
    }

    internal static bool IsKey(string key) => key is OperationKey or FieldKey || LevelIndex(key, out _, out _);

    private static bool LevelIndex(string key, out bool row, out int index)
    {
        row = key.StartsWith("RowLevel", StringComparison.Ordinal);
        string digits = row ? key["RowLevel".Length..] : key.StartsWith("ColumnLevel", StringComparison.Ordinal) ? key["ColumnLevel".Length..] : "";
        index = 0;
        return digits.Length == 1 && digits[0] is >= '1' and <= '4' && (index = digits[0] - '1') >= 0;
    }

    /// <summary>Write the grid again with the levels the Cross-Tab Expert holds. Returns the new payload.</summary>
    internal byte[] Change(IReadOnlyDictionary<string, string> values, IReadOnlySet<int> linked)
    {
        var rowSlots = new string?[MaxLevels];
        var columnSlots = new string?[MaxLevels];
        for (int i = 0; i < MaxLevels; i++)
        {
            rowSlots[i] = i < plan.Rows.Count ? plan.Rows[i].Field.Source : null;
            columnSlots[i] = i < plan.Columns.Count ? plan.Columns[i].Field.Source : null;
        }
        var calculation = plan.Value.Calculation;
        bool pair = plan.Value.PercentageSlot != null;
        string summarized = plan.Value.Field.Source;
        foreach (var (key, value) in values)
        {
            if (key == OperationKey)
            {
                pair = value == Pair;
                calculation = CrossTabCalculation.Find(pair ? "Sum" : value) is { UsesRank: false, UsesPercentile: false } found ? found
                    : throw new ArgumentException(CrossTabCalculation.Refusal(value, "Choose a cross-tab calculation without a rank or percentile."));
            }
            else if (key == FieldKey) summarized = value;
            else if (LevelIndex(key, out bool row, out int index)) (row ? rowSlots : columnSlots)[index] = value.Length == 0 ? null : value;
            else throw new ArgumentException("Choose an available cross-tab level.");
        }
        var rows = Resolve(choices, rowSlots.OfType<string>().ToArray(), columnSlots.OfType<string>().ToArray(), out var columns);
        var measure = Measure(part, summarized, calculation);

        // Keep the grid's own field entries, lowest slots first. A new level takes the next slot of its pool.
        // A removed level gives up the highest slots.
        var pool = NativeFieldPool.Locate(part.Payload, part.Records)!;
        var levels = Levels(plan).Select(l => l.Level).ToArray();
        int wanted = rows.Length + columns.Length;
        int[] orders = Slots(levels.Select(l => l.OrderSlot), pool.Count(NativeFieldPool.Formula), wanted, out var droppedOrders);
        int[] names = Slots(levels.Select(l => l.NameSlot), pool.Count(NativeFieldPool.GroupName), wanted, out var droppedNames);
        var next = plan with
        {
            Rows = rows.Select((f, i) => new Level(f, orders[i], names[i])).ToArray(),
            Columns = columns.Select((f, i) => new Level(f, orders[rows.Length + i], names[rows.Length + i])).ToArray(),
            Value = plan.Value with { Field = measure, Calculation = calculation,
                PercentageSlot = pair ? plan.Value.PercentageSlot ?? pool.Count(NativeFieldPool.Summary) : null }
        };
        if (next.Rows.Select(l => l.Field.Source).SequenceEqual(Rows) && next.Columns.Select(l => l.Field.Source).SequenceEqual(Columns) &&
            next.Value == plan.Value)
            return part.Payload;

        if (SharedOutside())
            throw new ArgumentException("Another object uses this cross-tab's fields. Remove that use first, then change the levels.");
        var foreign = FormulaNames(part, levels.Select(l => l.OrderSlot));
        if (Levels(next).Select(l => OrderName(l.Row, next.Grid, l.Index)).FirstOrDefault(foreign.Contains) is { } clash)
            throw new ArgumentException($"The report has a formula named '{clash}'. Rename it, then change the levels.");
        var (records, bounds) = Records(next);
        var section = part.WritableSections[control.Section];
        int from = part.Records[control.Start].StreamOffset, to = NativeFieldPool.EndOf(part.Records, part.Records[control.End]);
        byte[] payload = section.ReplaceObject(part.Payload, from, to, records, bounds.Top + bounds.Height);

        int formulas = pool.Count(NativeFieldPool.Formula), groupNames = pool.Count(NativeFieldPool.GroupName);
        var changes = new List<(NativeFieldPool.Kind, int, byte[]?)>();
        var appends = new List<(NativeFieldPool.Kind, byte[])>();
        foreach (var (kind, index, entry) in PoolEntries(next))
        {
            int count = kind == NativeFieldPool.Formula ? formulas : kind == NativeFieldPool.GroupName ? groupNames : pool.Count(kind);
            if (index < count) changes.Add((kind, index, entry));
            else appends.Add((kind, entry));
        }
        // PoolEntries yields appends in field-manager order, including a new percentage between formulas and group names.
        payload = NativeFieldPool.Locate(payload, part.Records)!.Edit(changes, appends);
        int[] dropped = !pair && plan.Value.PercentageSlot is int slot ? [slot] : [];
        if (droppedOrders.Length + droppedNames.Length + dropped.Length == 0) return payload;
        return Retire(payload, droppedOrders, droppedNames, dropped, linked)
            ?? throw new ArgumentException("RptStudio cannot remove this level or summary: the fields after it in the report's field list are used in a way that it cannot renumber.");
    }

    /// <summary>
    /// This design without the grid's own order formulas, group names and summary, once the grid itself is deleted. The
    /// entries stay, unused, when another object uses one or when the later entries cannot be renumbered.
    /// </summary>
    internal byte[] WithoutEntries(byte[] payload, IReadOnlySet<int> linked)
    {
        if (SharedOutside()) return payload;
        var levels = Levels(plan).Select(l => l.Level).ToArray();
        int[] slots = plan.Value.PercentageSlot is int slot ? [plan.Value.Slot, slot] : [plan.Value.Slot];
        return Retire(payload, levels.Select(l => l.OrderSlot).ToArray(), levels.Select(l => l.NameSlot).ToArray(), slots, linked) ?? payload;
    }

    private static readonly Regex GeneratedName = new(@"^(Group|Row|Column) #\d+ Name$", RegexOptions.CultureInvariant);

    private byte[]? Retire(byte[] payload, int[] orders, int[] names, int[] summaries, IReadOnlySet<int> linked)
    {
        // A subreport link stores a formula's slot in the parent report, which this design does not hold.
        if (orders.Length > 0 && linked.Any(slot => slot >= orders.Min())) return null;
        var records = TslvReader.ReadAll(payload);
        // A running total can keep a condition by its slot alone, with no name to find it by.
        if (records.Where(r => r.Tag == 128).SelectMany(NativeRunningTotals.Triggers).Any(t => t.Name.Length == 0 && t.Slot != ushort.MaxValue &&
            (t.Pool == 1 && orders.Any(o => t.Slot >= o) || t.Pool == 4 && names.Any(n => t.Slot >= n)))) return null;
        var pool = NativeFieldPool.Locate(payload, records)!;
        var measures = pool.Entries(NativeFieldPool.Summary).Select(e =>
            NativeDatabaseFields.Nested(e.Data, 126, out var body) ? NativeSummaryDefinition.Read(body)?.Summarized.Name : null).ToArray();
        // A placement names a summary by its caption, which names the summarized field.
        bool Named(NativeFieldPool.Kind kind, int slot, string text) =>
            kind == NativeFieldPool.Formula ? part.Formulas.ElementAtOrDefault(slot) is { } formula && text.TrimStart('@').Equals(formula.Name, StringComparison.OrdinalIgnoreCase) :
            kind == NativeFieldPool.GroupName ? GeneratedName.IsMatch(text) :
            measures.ElementAtOrDefault(slot) is { Length: > 0 } measure && text.Contains(measure, StringComparison.OrdinalIgnoreCase);
        byte[]? result = pool.Retire(new Dictionary<NativeFieldPool.Kind, int[]>
        {
            [NativeFieldPool.Formula] = orders, [NativeFieldPool.GroupName] = names, [NativeFieldPool.Summary] = summaries
        }, Named);
        if (result == null) return null;
        // Every formatting formula must still have the uses it had.
        var after = NativeConditions.CountUses(TslvReader.ReadAll(result));
        var expected = NativeConditions.CountUses(records).ToDictionary(u => u.Key - orders.Count(o => o < u.Key), u => u.Value);
        return after.Count == expected.Count && after.All(u => expected.GetValueOrDefault(u.Key) == u.Value) ? result : null;
    }

    // A change rewrites the grid's group names, order formulas and summary, and can remove some of them.
    // An object outside the grid that uses one would then show another field, or a removed one. Look for
    // uses by name and by slot, as the Crystal grid editors do: a stored reference may carry another caption.
    private bool SharedOutside() => SharedOutside(part, control, plan.Value, plan);

    internal static bool SharedOutside(ReportDefinitionPart part, ControlRecord control, Summary value, Plan? layout = null)
    {
        int from = part.Records[control.Start].StreamOffset, to = NativeFieldPool.EndOf(part.Records, part.Records[control.End]);
        bool Outside(string name, byte pool, int slot) =>
            NativeFieldPool.FindReferences(part.Payload, name, pool, slot).Any(r => r.At < from || r.At >= to);
        var levels = layout == null ? [] : Levels(layout).ToArray();
        int summary = value.Slot;
        if (levels.Any(l => Outside(Caption(l.Row, l.Index), 4, l.Level.NameSlot) ||
                Outside("@" + OrderName(l.Row, layout!.Grid, l.Index), 1, l.Level.OrderSlot)) ||
            Outside(value.Calculation.Caption(value.Field.Source, value.Parameter), 2, summary) ||
            value.PercentageSlot is int otherSlot && Outside("Percentage of Sum of " + value.Field.Source, 2, otherSlot))
            return true;
        var orders = levels.Select(l => l.Level.OrderSlot).ToHashSet();
        var names = levels.Select(l => l.Level.NameSlot).ToHashSet();
        // Every grid names its group names "Row #1 Name" and so on, and two grids can share a summary
        // caption, so only the order formula names, which carry the grid number, identify this grid by name.
        var links = levels.Select(l => OrderName(l.Row, layout!.Grid, l.Index)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A name stands for one of the grid's order formulas when it starts with "@", which print reads
        // as a formula whatever pool is stored, or in a formula reference (pool 1). A database column
        // can have the bare name.
        bool Named(string name, byte? pool) => (name.StartsWith('@') || pool is null or 1) && links.Contains(name.TrimStart('@'));
        // The grid's own summary entry is in the field list, outside the grid's records.
        int ownSummary = NativeFieldPool.Locate(part.Payload, part.Records)?.Entries(NativeFieldPool.Summary) is { } summaries &&
            (uint)summary < summaries.Count ? summaries[summary].StreamOffset : -1;
        bool Uses(byte pool, int slot) => pool == 1 && orders.Contains(slot) || pool == 4 && names.Contains(slot) ||
            pool == 2 && (slot == summary || slot == value.PercentageSlot);

        foreach (var record in part.Records)
        {
            if (record.StreamOffset >= from && record.StreamOffset < to) continue;
            if (record.Tag is 159 or 161)
            {
                if (orders.Any(o => NativeCrossTabRow.UsesControlSlot(record, 1, o)) || names.Any(n => NativeCrossTabRow.UsesControlSlot(record, 4, n)) ||
                    NativeCrossTabRow.UsesControlSlot(record, 2, summary) ||
                    value.PercentageSlot is int second && NativeCrossTabRow.UsesControlSlot(record, 2, second)) return true;
            }
            else if (record.Tag == 229)
            {
                if (levels.Any(l => NativeCrossTabRow.UsesAxisSlot(record, l.Level.NameSlot, l.Level.OrderSlot))) return true;
            }
            // Summaries and running totals, in the field list or inside a chart, that summarize one of the
            // grid's fields; a running total can also reset or evaluate on one.
            else if (record.Tag is 127 or 128)
            {
                if (record.StreamOffset != ownSummary && NativeDatabaseFields.Nested(record.Data, 126, out var body) &&
                    NativeSummaryDefinition.Read(body) is { } other &&
                    (Uses(other.Summarized.Pool, other.Summarized.Slot) || Uses(other.Secondary.Pool, other.Secondary.Slot) ||
                     Named(other.Summarized.Name, other.Summarized.Pool) || Named(other.Secondary.Name, other.Secondary.Pool) ||
                     record.Tag == 128 && NativeRunningTotals.Triggers(record).Any(t => Uses(t.Pool, t.Slot) || Named(t.Name, t.Pool))))
                    return true;
            }
            else if (record.Tag == 41)
            {
                if (record.ReadMutf8String(0, out int after) is { Length: > 0 } && after + 3 <= record.Data.Length &&
                    Uses(record.Data[after], BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(after + 1)))) return true;
            }
            else if (record.Tag is 262 or 196 or 287)
            {
                // A subreport link (from byte 2) and a field embedded in a text (from byte 0) store a name,
                // then the pool and slot. Print resolves an embedded field by its name.
                int at = record.Tag switch { 262 => 2, 287 => 6, _ => 0 };
                if (at >= record.Data.Length) continue;
                if (record.ReadMutf8String(at, out int used) is not { } name) continue;
                bool stored = at + used + 3 <= record.Data.Length;
                byte? pool = stored ? record.Data[at + used] : null;
                if (Named(name, pool) || stored && Uses(record.Data[at + used], BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(at + used + 1))))
                    return true;
            }
        }
        if (part.Controls.Any(c => c.GridId != control.Id && (c.FormulaOrdinal is int f && orders.Contains(f) ||
                c.SummarySlot is int used && Uses(2, used) || c.GridField is { } g && Uses(g.Pool, g.Slot))) ||
            NativeConditions.CountUses(part.Records).Keys.Any(orders.Contains)) return true;
        return part.Formulas.Concat(part.CustomFunctions).OfType<NativeFormula>().SelectMany(f => f.Dependencies)
            .Any(d => d.Entry.Length >= 3 && Uses(d.Entry[^3], BinaryPrimitives.ReadUInt16BigEndian(d.Entry.AsSpan(^2))));
    }

    private static int[] Slots(IEnumerable<int> current, int count, int wanted, out int[] dropped)
    {
        var kept = current.Order().ToList();
        dropped = [];
        if (wanted < kept.Count)
        {
            dropped = kept.Skip(wanted).ToArray();
            kept = kept.Take(wanted).ToList();
        }
        for (int slot = count; kept.Count < wanted; slot++) kept.Add(slot);
        return kept.ToArray();
    }
}
