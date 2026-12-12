using System.Buffers.Binary;
using System.Text;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// Tag 126 is shared by ordinary summaries (127) and running totals (128).
// The enclosing record determines how to fill the unused second input.
internal sealed record NativeSummaryDefinition(string Name, byte Operation, int Parameter,
    NativeSummaryDefinition.Reference Summarized, NativeSummaryDefinition.Reference Secondary)
{
    internal static NativeSummaryDefinition? Read(byte[] data)
    {
        if (!NativeDatabaseFields.Nested(data, 113, out var definition) ||
            ReadString(definition, 0, out _) is not { } name) return null;
        int at = 8 + definition.Length;
        if (at + 4 > data.Length) return null;
        byte operation = data[at];
        int parameter = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 2));
        at += 4;
        return ReadReference(data, ref at) is { } first && ReadReference(data, ref at) is { } second
            ? new(name, operation, parameter, first, second) : null;
    }

    internal byte[] Encode(NativeDatabaseFields.StorageType result)
    {
        var value = Frame(113, [..String(Name), result.Type, ..UInt16(result.Width), ..String(""), ..Int32(result.ByteLength)]);
        return Frame(126, [..value, Operation, 0, ..UInt16(Parameter), ..Summarized.Encode(), ..Secondary.Encode(), ..Int32(0)]);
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
