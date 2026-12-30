using System.Buffers.Binary;
using System.Text;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// What printing needs to calculate one placed summary itself. ShareOf is the number of the group whose total a
// percentage divides by, 0 the whole report. Problem says why the value cannot be calculated.
internal sealed record PrintedSummary(byte Operation, int Parameter = 0, int? ShareOf = null, string? Second = null, string? Problem = null)
{
    internal bool TwoFields => Operation is 10 or 11 or 12;

    /// <summary>Whether print finds this "table.column" or "@formula" by its name. With another period, as in a SQL command's
    /// column "SUM(T.AMOUNT)", the mark of another kind of field or a space at an end, it can read another field.</summary>
    internal static bool PrintReads(string source)
    {
        string[] names = source.StartsWith('@') ? [source[1..]] : source.Split('.');
        return names.Length == (source.StartsWith('@') ? 1 : 2) &&
            names.All(n => n.Length > 0 && n == n.Trim() && !n.Contains('.') && n[0] is not ('@' or '#' or '?' or '%'));
    }

    /// <summary>The summarized database field or @formula, which a caption can misname.</summary>
    internal string? Source { get; init; }
    /// <summary>The number of the group that the summary is stored for, 0 the whole report.</summary>
    internal int? Owner { get; init; }
}

// Tag 126 is shared by ordinary summaries (127) and running totals (128).
// The enclosing record determines how to fill the unused second input.
internal sealed record NativeSummaryDefinition(string Name, byte Operation, int Parameter,
    NativeSummaryDefinition.Reference Summarized, NativeSummaryDefinition.Reference Secondary)
{
    /// <summary>For a percentage, the number of the group whose total it is a share of: 1 the outermost, 0 the whole
    /// report. Null for an ordinary summary. The calculation itself stays in <see cref="Operation"/>.</summary>
    internal int? ShareOf { get; init; }
    /// <summary>Set when a cross-tab shows the summary as a percentage.</summary>
    internal byte GridShare { get; init; }
    internal bool ColumnPercentage { get; init; }
    /// <summary>Set when a hierarchical group adds the values of the groups below it.</summary>
    internal bool Hierarchical { get; init; }

    internal static NativeSummaryDefinition? Read(byte[] data)
    {
        if (!NativeDatabaseFields.Nested(data, 113, out var definition) ||
            ReadString(definition, 0, out _) is not { } name) return null;
        int at = 8 + definition.Length;
        if (at + 4 > data.Length) return null;
        byte operation = data[at];
        int parameter = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 2));
        at += 4;
        if (ReadReference(data, ref at) is not { } first || ReadReference(data, ref at) is not { } second) return null;
        // After the second reference: Int16 1 and the Int16 number of the group for a percentage in a group, or Int16 0.
        // Then a byte for a hierarchical summary and a byte for a percentage in a cross-tab, which an Int16 follows.
        var tail = data.AsSpan(at);
        int? share = tail.Length == 6 && BinaryPrimitives.ReadInt16BigEndian(tail) == 1 ? BinaryPrimitives.ReadUInt16BigEndian(tail[2..]) : null;
        int flags = share == null ? 2 : 4;
        return new(name, operation, parameter, first, second)
        {
            ShareOf = share, Hierarchical = tail.Length > flags && tail[flags] != 0,
            GridShare = tail.Length > flags + 1 ? tail[flags + 1] : (byte)0,
            ColumnPercentage = tail is [0, 0, 0, 1, 0, 0]
        };
    }

    internal byte[] Encode(NativeDatabaseFields.StorageType result)
    {
        var value = Frame(113, [..String(Name), result.Type, ..UInt16(result.Width), ..String(""), ..Int32(result.ByteLength)]);
        byte[] share = ShareOf is int level ? [..UInt16(1), ..UInt16(level), 0, 0] :
            ColumnPercentage ? [0, 0, 0, 1, 0, 0] : Int32(0);
        return Frame(126, [..value, Operation, 0, ..UInt16(Parameter), ..Summarized.Encode(), ..Secondary.Encode(), ..share]);
    }

    internal sealed record Reference(string Name, byte Pool, int Slot)
    {
        internal static Reference Database(NativeDatabaseFields.Field field) => new(field.Source, 0, field.Slot);
        internal byte[] Encode() => [..String(Name), Pool, ..UInt16(Slot)];
    }

    // A field reference: its name, its pool and its slot in that pool.
    internal static Reference? ReadReference(byte[] data, ref int at)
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
