using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

internal sealed record StoredFormula(string Name, ReportFormula Formula)
{
    internal static IEnumerable<StoredFormula> Read(IEnumerable<TslvRecord> records)
    {
        foreach (var wrapper in records.Where(r => r.Tag == 119))
        {
            if (wrapper.ParseChildren().FirstOrDefault() is not { Tag: 118 } body ||
                body.ParseChildren().FirstOrDefault() is not { Tag: 113 } definition ||
                definition.ReadMutf8String(0, out int nameSize) is not { Length: > 0 } name ||
                body.Data.Length < definition.Data.Length + 10) continue;
            int offset = definition.Data.Length + 8;
            int references = body.ReadInt16BE(offset);
            offset += 2;
            bool valid = true;
            for (int i = 0; i < references && valid; i++)
            {
                if (!ReadString(body, ref offset, out _) || body.ReadOrdinal(ref offset) < 0 ||
                    offset + 2 > body.Data.Length) valid = false;
                else offset += 2; // Field index in its pool.
            }
            if (!valid || !ReadString(body, ref offset, out string text)) continue;
            if (body.ReadOrdinal(ref offset) < 0 || body.ReadOrdinal(ref offset) < 0 ||
                body.Data.Length - offset < 14) continue;
            offset += 14; // Seven option words precede the optional authoring dialect.
            int dialect = body.ReadOrdinal(ref offset);
            yield return new(name.TrimStart('@'), new(text, Basic: dialect == 1) {
                DefaultValuesForNulls = body.ReadOrdinal(ref offset) == 1,
                ResultKind = nameSize < definition.Data.Length ? ReportScripts.ResultKind(definition.Data[nameSize]) : 0
            });
        }
    }

    private static bool ReadString(TslvRecord record, ref int offset, out string text)
    {
        text = "";
        if (record.Data.Length - offset < 4) return false;
        int size = record.ReadInt32BE(offset);
        if (size < 0 || size > record.Data.Length - offset - 4) return false;
        text = record.ReadMutf8String(offset, out _) ?? "";
        offset += 4 + size;
        return true;
    }

}

internal static class NativeRecordValues
{
    internal static int ReadOrdinal(this TslvRecord record, ref int at)
    {
        var data = record.Data;
        if (at >= data.Length) return -1;
        int first = data[at++];
        if (first < 128) return first;
        return at < data.Length ? ((first & 127) << 8) | data[at++] : -1;
    }
}
