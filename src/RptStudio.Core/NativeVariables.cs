using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

internal static class NativeVariables
{
    private static (TslvRecord Header, TslvRecord End, List<TslvRecord> Entries) Table(List<TslvRecord> records)
    {
        int start = records.FindIndex(r => r.Tag == 278);
        int end = records.FindIndex(r => r.Tag == 279);
        if (start < 0 || end <= start || records[start] is not { Schema: 0x700, Data.Length: 2 } header ||
            BinaryPrimitives.ReadUInt16BigEndian(header.Data) != end - start - 1 ||
            records.Skip(start + 1).Take(end - start - 1).Any(r => r.Tag != 280))
            throw new ArgumentException("This report does not have a writable native formula variable table.");
        return (header, records[end], records.GetRange(start + 1, end - start - 1));
    }

    internal static IReadOnlyList<FormulaEngine.Variable> New(ReportDefinitionPart part, IReadOnlyList<FormulaEngine.Variable> variables)
    {
        if (variables.Count == 0) return [];
        var (_, _, entries) = Table(part.Records);
        var known = new Dictionary<string, (int Type, int Scope)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var name = entry.ReadMutf8String(0, out int at);
            if (name == null || at + 2 > entry.Data.Length) throw new ArgumentException("This report has an unreadable formula variable.");
            int type = entry.ReadOrdinal(ref at);
            int scope = entry.ReadOrdinal(ref at);
            if (type < 0 || scope < 0 || at != entry.Data.Length || !known.TryAdd(name, (type, scope)))
                throw new ArgumentException("This report has an ambiguous formula variable table.");
        }
        var result = new List<FormulaEngine.Variable>();
        foreach (var variable in variables)
        {
            if (known.TryGetValue(variable.Name, out var stored))
            {
                if (stored.Type != variable.Kind || stored.Scope != variable.Scope)
                    throw new ArgumentException($"Variable '{variable.Name}' already has a different type or scope in this report.");
            }
            else
            {
                known.Add(variable.Name, (variable.Kind, variable.Scope));
                result.Add(variable);
            }
        }
        if (entries.Count + result.Count > ushort.MaxValue) throw new ArgumentException("The formula variable table is full.");
        return result;
    }

    internal static byte[] Append(byte[] payload, IReadOnlyList<FormulaEngine.Variable> variables)
    {
        if (variables.Count == 0) return payload;
        // The formula and database-field edits can move the table. Resolve its offsets in the edited payload.
        var (header, end, entries) = Table(TslvReader.ReadAll(payload));
        using var output = new MemoryStream();
        output.Write(payload, 0, header.StreamOffset);
        output.Write(Frame(278, UInt16(entries.Count + variables.Count)));
        int afterCount = header.StreamOffset + 8 + header.Data.Length;
        output.Write(payload, afterCount, end.StreamOffset - afterCount);
        foreach (var v in variables) output.Write(Frame(280, [..FormulaString.Native(v.Name), v.Kind, v.Scope]));
        output.Write(payload.AsSpan(end.StreamOffset));
        return output.ToArray();
    }
}
