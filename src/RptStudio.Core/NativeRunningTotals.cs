using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>When a running total adds a record or starts over. Kind 0 is every record
/// (evaluate) or never (reset), 1 a change of <see cref="Field"/>, 2 a change of group
/// <see cref="Group"/> (1 is the outermost) and 3 a condition formula.</summary>
internal sealed record RunningTotalTrigger(int Kind, string? Field = null, int Group = 0, ReportFormula? Formula = null);

/// <summary>
/// A running total as its tag-128 record stores it. The operation is Crystal's summary
/// operation (0 Sum to 18 Nth most frequent), <see cref="Parameter"/> its N or P, and the
/// secondary field the second field of a correlation, covariance or weighted average.
/// </summary>
internal sealed record NativeRunningTotal(string Name, int Operation, int Parameter, string Summarized, string Secondary,
    RunningTotalTrigger Reset, RunningTotalTrigger Evaluate)
{
    /// <summary>The value type a summarized database field's declaration stores (its tag-115
    /// type), null for a formula or an unreadable declaration.</summary>
    internal int? SummarizedType { get; init; }
}

internal static class NativeRunningTotals
{
    private const int Header = 8;

    // The field manager is a flat run: 111, then the pools, then 112. Running totals are the
    // tag-128 records in creation order; a condition formula is named by its slot among the
    // tag-119 formula records of the same run, and a database field by its slot among the
    // tag-115 declarations (pool 0).
    internal static IReadOnlyList<NativeRunningTotal> Read(ReportDefinitionPart part)
    {
        var records = part.Records;
        int start = records.FindIndex(r => r.Tag == 111);
        if (start < 0 || records.Count(r => r.Tag == 111) != 1) return [];
        int end = records.FindIndex(start + 1, r => r.Tag == 112);
        if (end < 0) return [];
        var run = records.GetRange(start + 1, end - start - 1);
        var formulas = run.Where(r => r.Tag == 119).ToArray();
        var fields = run.Where(r => r.Tag == 115).ToArray();
        var result = new List<NativeRunningTotal>();
        foreach (var record in run.Where(r => r.Tag == 128 && r.Schema == 0x700))
            if (Decode(record.Data, formulas, fields, part) is { } total) result.Add(total);
        return result;
    }

    private static NativeRunningTotal? Decode(byte[] data, TslvRecord[] formulas, TslvRecord[] fields, ReportDefinitionPart part)
    {
        // 128: 126 frame, reset condition, evaluate condition, UInt16 0.
        if (!NativeDatabaseFields.Nested(data, 126, out var total) || !NativeDatabaseFields.Nested(total, 113, out var definition))
            return null;
        if (ReadString(definition, 0, out int at) is not { Length: > 0 } name) return null;
        // 126 after its 113 frame: operation byte, 0, UInt16BE N or P, the summarized and the
        // secondary field references, Int32 0.
        at = Header + definition.Length;
        if (at + 4 > total.Length) return null;
        int operation = total[at];
        int parameter = BinaryPrimitives.ReadUInt16BigEndian(total.AsSpan(at + 2));
        at += 4;
        if (operation > 18 || ReadReference(total, ref at) is not { } summarized || ReadReference(total, ref at) is not { } secondary)
            return null;
        int next = Header + total.Length;
        if (ReadCondition(data, ref next, formulas, part) is not { } reset || ReadCondition(data, ref next, formulas, part) is not { } evaluate)
            return null;
        return new(name, operation, parameter, summarized.Name, secondary.Name, reset, evaluate)
        {
            SummarizedType = summarized.Pool == 0 ? DeclaredType(summarized, fields) : null
        };
    }

    // The type a database field's declaration stores, when the slot names a declaration of the
    // referenced column.
    private static int? DeclaredType(Reference field, TslvRecord[] fields) =>
        field.Slot < fields.Length && NativeDatabaseFields.StoredType(fields[field.Slot].Data) is { } declaration &&
        (field.Name.Equals(declaration.Name, StringComparison.OrdinalIgnoreCase) ||
         field.Name.EndsWith("." + declaration.Name, StringComparison.OrdinalIgnoreCase)) ? declaration.Type : null;

    private static RunningTotalTrigger? ReadCondition(byte[] data, ref int at, TslvRecord[] formulas, ReportDefinitionPart part)
    {
        if (at >= data.Length) return null;
        int kind = data[at++];
        switch (kind)
        {
            case 0: return new(0);
            case 1: return ReadReference(data, ref at) is { Name.Length: > 0 } field ? new(1, Field: field.Name) : null;
            case 2:
                if (at + 2 > data.Length) return null;
                int group = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
                at += 2;
                return group > 0 ? new(2, Group: group) : null;
            case 3:
                // A condition saved without its text (slot 0xFFFF) has nothing to evaluate.
                if (ReadReference(data, ref at) is not { Pool: 1 } reference || reference.Slot >= formulas.Length) return null;
                var record = formulas[reference.Slot];
                var formula = part.Formulas.FirstOrDefault(f => f?.Wrapper.StreamOffset == record.StreamOffset)?.Expression
                    ?? StoredFormula.Read([record]).FirstOrDefault()?.Formula;
                return formula == null ? null : new(3, Formula: formula);
            default: return null;
        }
    }

    private sealed record Reference(string Name, byte Pool, int Slot);

    // A field reference: its name, its pool and its slot in that pool.
    private static Reference? ReadReference(byte[] data, ref int at)
    {
        if (ReadString(data, at, out int size) is not { } name || at + size + 3 > data.Length) return null;
        at += size;
        byte pool = data[at];
        int slot = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 1));
        at += 3;
        return new(name, pool, slot);
    }

    // Int32BE length including the terminating zero, then the UTF-8 text.
    private static string? ReadString(byte[] data, int at, out int size)
    {
        size = 0;
        if (at + 4 > data.Length) return null;
        int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
        if (length < 1 || length > data.Length - at - 4 || data[at + 3 + length] != 0) return null;
        size = 4 + length;
        return Encoding.UTF8.GetString(data, at + 4, length - 1);
    }
}
