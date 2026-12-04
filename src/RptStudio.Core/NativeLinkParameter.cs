using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

internal sealed record NativeLinkParameter(int Id, string Name, byte? ScalarType)
{
    internal static HashSet<int> UniqueIds(ReportDefinitionPart root)
    {
        var ids = new HashSet<int>();
        if (root.Children.Count == 0) return ids;
        var duplicates = new HashSet<int>();
        foreach (var record in root.Parts().SelectMany(part => part.Records).Where(r => r.Tag == 122))
        {
            // A parameter index can also key saved values in the root compound file.
            if (Header(record) is not { } header) return [];
            if (!ids.Add(header.Id)) duplicates.Add(header.Id);
        }
        ids.ExceptWith(duplicates);
        return ids;
    }

    internal static NativeLinkParameter? Read(TslvRecord record)
    {
        if (Header(record) is not { } header) return null;
        byte? type = record.Schema is 0x0700 or 0x0701 && !header.Name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase)
            && IsSingleValue(record, header.AfterId, header.Type) ? header.Type : null;
        return new(header.Id, header.Name, type);
    }

    private static (int Id, string Name, byte Type, int AfterId)? Header(TslvRecord record)
    {
        if (record.ParseChildren().FirstOrDefault() is not { Tag: 113 } header ||
            header.ReadMutf8String(0, out int used) is not { Length: > 0 } name ||
            record.Data.Length < header.Data.Length + 10) return null;
        int index = 8 + header.Data.Length;
        byte type = used < header.Data.Length ? header.Data[used] : byte.MaxValue;
        return (record.ReadInt16BE(index), name.TrimStart('?'), type, index + 2);
    }

    private static bool IsSingleValue(TslvRecord record, int at, byte type)
    {
        if (type is not (6 or 7 or 8 or 9 or 10 or 11 or 15) || !SkipString(record, ref at)) return false;
        at += 2;
        if (!SkipString(record, ref at) || record.Data.Length - at < 4) return false;
        at += 3; // Source field handle.
        if (record.ReadOrdinal(ref at) != type || record.Data.Length - at < 2) return false;
        int values = record.ReadInt16BE(at);
        at += 2;
        int countWidth = record.Schema == 0x0700 ? 2 : 4;
        for (int i = 0; i < values; i++)
        {
            if (record.Data.Length - at < countWidth) return false;
            int length = countWidth == 2 ? record.ReadInt16BE(at) : record.ReadInt32BE(at);
            at += countWidth;
            if (length < 0) return false;
            if (length == 0) continue;
            if (type == 11)
            {
                if (!SkipString(record, ref at)) return false;
            }
            else at += type switch { 8 => 2, 9 or 10 => 4, _ => 8 };
        }
        at += 18; // Numeric bound flag and two doubles.
        if (!SkipString(record, ref at) || record.Data.Length - at < 33) return false;
        at += 32; // Native date/time bounds precede the parameter kind and acceptance flags.
        int kind = record.ReadOrdinal(ref at);
        return kind is 0 or 2 && record.Data.Length - at >= 6 && record.ReadInt16BE(at) == 0 &&
            record.ReadInt16BE(at + 2) <= 1 && record.ReadInt16BE(at + 4) == 0;
    }

    private static bool SkipString(TslvRecord record, ref int at)
    {
        if (record.Data.Length - at < 4) return false;
        int length = record.ReadInt32BE(at);
        if (length < 0 || length > record.Data.Length - at - 4) return false;
        at += 4 + length;
        return length == 0 || record.Data[at - 1] == 0;
    }
}
