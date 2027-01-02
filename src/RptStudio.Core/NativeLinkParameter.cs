using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

internal sealed record NativeLinkParameter(int Id, string Name, byte? ScalarType)
{
    internal NativeParameterPrompt? Prompt { get; init; }
    /// <summary>The value type of a <c>Pm-</c> parameter that a subreport link can feed, or null.</summary>
    internal byte? PmType { get; init; }
    // A name alone can also be an older, implicit link. Only the marked definition
    // distinguishes a link-created parameter from one that just shares its name.
    internal bool HasKnownLinkDefinition { get; init; }
    /// <summary>
    /// The value type of an ordinary parameter whose stored links stay readable and removable, or null. It is
    /// <see cref="ScalarType"/>, and also a range parameter, which earlier versions linked.
    /// </summary>
    internal byte? StoredType { get; init; }

    internal static IReadOnlyDictionary<string, NativeParameterPrompt> Prompts(ReportDefinitionPart part, IReadOnlySet<int>? uniqueIds) =>
        part.Records.Where(r => r.Tag == 122).Select(Read).OfType<NativeLinkParameter>()
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).Select(g => g.Single().Prompt).OfType<NativeParameterPrompt>()
            .ToDictionary(p => p.Name, p => p with { CanReadSaved = uniqueIds?.Contains(p.Id) != false }, StringComparer.OrdinalIgnoreCase);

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
        int at = record.Schema is 0x0700 or 0x0701 ? AcceptanceFlags(record, header.AfterId, header.Type) : -1;
        // A link feeds one discrete value, so the parameter takes neither several values (the third flag word) nor a
        // range (the fifth). Some stored parameters set neither kind word, so the fourth, discrete, is not required.
        bool one = at >= 0 && record.ReadInt16BE(at + 2) <= 1 && record.ReadInt16BE(at + 4) == 0;
        bool single = one && record.Data.Length - at >= 10 && record.ReadInt16BE(at + 8) == 0;
        bool pm = header.Name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase);
        bool stored = one && record.ReadInt16BE(at) == 0 && !pm;
        // SP40 sets the word after the prompt text even for a non-nullable link parameter.
        bool created = single && pm && LinkMark(record, header.AfterId);
        bool fed = created || single && pm && record.ReadInt16BE(at) == 0;
        NativeParameterPrompt? prompt = null;
        if (at >= 0 && record.Data.Length - at >= 14 && record.ReadInt16BE(at + 4) <= 1 &&
            record.ReadInt16BE(at + 6) <= 1 && record.ReadInt16BE(at + 8) <= 1)
        {
            bool discrete = record.ReadInt16BE(at + 6) == 1, range = record.ReadInt16BE(at + 8) == 1;
            if (discrete || range)
                prompt = new(header.Id, header.Name, header.Type, record.ReadInt16BE(at + 4) == 1, discrete, range,
                    record.ReadInt16BE(record.Data.Length - 2) == 1) { Choices = StaticChoices(record) };
        }
        return new(header.Id, header.Name, stored && single ? header.Type : null)
            { Prompt = prompt, PmType = fed ? header.Type : null, StoredType = stored ? header.Type : null,
                HasKnownLinkDefinition = created && NativeSubreportLink.NewParameterType(header.Type) != null };
    }

    // The values of a list that refuses any other answer, in the dialog's invariant text. Null when the parameter
    // takes custom values, or when RptStudio cannot read its list.
    private static IReadOnlyList<string>? StaticChoices(TslvRecord record)
    {
        if (NativeParameterRecord.Read(record)?.Definition is not { AllowCustomValues: false, Values.Count: > 0 } definition) return null;
        return definition.Values.Select(v => v.Value).ToArray();
    }

    private static bool LinkMark(TslvRecord record, int at) =>
        SkipString(record, ref at) && record.Data.Length - at >= 2 && record.ReadInt16BE(at) == 1;

    private static (int Id, string Name, byte Type, int AfterId)? Header(TslvRecord record)
    {
        if (record.ParseChildren().FirstOrDefault() is not { Tag: 113 } header ||
            header.ReadMutf8String(0, out int used) is not { Length: > 0 } name ||
            record.Data.Length < header.Data.Length + 10) return null;
        int index = 8 + header.Data.Length;
        byte type = used < header.Data.Length ? header.Data[used] : byte.MaxValue;
        return (record.ReadInt16BE(index), name.TrimStart('?'), type, index + 2);
    }

    private static int AcceptanceFlags(TslvRecord record, int at, byte type)
    {
        if (type is not (6 or 7 or 8 or 9 or 10 or 11 or 15) || !SkipString(record, ref at)) return -1;
        at += 2;
        if (!SkipString(record, ref at) || record.Data.Length - at < 4) return -1;
        at += 3; // Source field handle.
        if (record.ReadOrdinal(ref at) != type || record.Data.Length - at < 2) return -1;
        int values = record.ReadInt16BE(at);
        at += 2;
        int countWidth = record.Schema == 0x0700 ? 2 : 4;
        for (int i = 0; i < values; i++)
        {
            if (record.Data.Length - at < countWidth) return -1;
            int length = countWidth == 2 ? record.ReadInt16BE(at) : record.ReadInt32BE(at);
            at += countWidth;
            if (length < 0) return -1;
            if (length == 0) continue;
            if (type == 11)
            {
                if (!SkipString(record, ref at)) return -1;
            }
            else at += type switch { 8 => 2, 9 or 10 => 4, _ => 8 };
        }
        at += 18; // Numeric bound flag and two doubles.
        if (!SkipString(record, ref at) || record.Data.Length - at < 33) return -1;
        at += 32; // Native date/time bounds precede the parameter kind and acceptance flags.
        int kind = record.ReadOrdinal(ref at);
        return kind is 0 or 2 && record.Data.Length - at >= 6 ? at : -1;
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
