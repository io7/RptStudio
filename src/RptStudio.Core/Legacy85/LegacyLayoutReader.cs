using System.Text;
using OpenMcdf;

namespace RptStudio.Core.Legacy85;

internal static class LegacyLayoutReader
{
    internal static LegacyLayout Inspect(Storage storage, byte[] contents, Encoding encoding)
    {
        LegacyModel model;
        try { model = LegacyGrammar.Read(contents, encoding); }
        catch (InvalidDataException)
        {
            // Keep the existing class and field inspection available on partial
            // archives and other variants. Never report partial layout counts.
            return new(0, 0, 0, "This archive uses a layout that RptStudio cannot count.");
        }
        if (!EmptySectionStreams(storage))
            return new(model.Areas.Count, model.Sections.Count, model.Objects.Count,
                "This report contains additional section data that RptStudio cannot read.");
        return new(model.Areas.Count, model.Sections.Count, model.Objects.Count)
        {
            SectionList = BuildSectionList(model)
        };
    }

    private static LegacyLayoutSection[] BuildSectionList(LegacyModel model)
    {
        var areas = model.Areas.ToDictionary(a => a.Id);
        var sections = model.Sections.ToDictionary(s => s.Id);
        var areaCounts = model.Areas
            .GroupBy(a => (a.Kind, a.Header, a.Group))
            .ToDictionary(g => g.Key, g => g.Count());
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new LegacyLayoutSection[model.SectionOrder.Length];
        for (int index = 0; index < model.SectionOrder.Length; index++)
        {
            var section = sections[model.SectionOrder[index]];
            var area = areas[section.Area];
            bool uniqueArea = areaCounts[(section.Kind, section.Header, section.Group)] == 1;
            (string Code, string Label)? mapped = uniqueArea ? (section.Kind, section.Header, section.Group) switch
            {
                (2, true, 0) => ("RH", "Report header"),
                (1, true, 0) => ("PH", "Page header"),
                (3, true, int g) when g >= 0 && g < model.Groups.Count => ($"GH{g + 1}", $"Group header {g + 1}"),
                (4, true, 0) => ("D", "Details"),
                (3, false, int g) when g >= 0 && g < model.Groups.Count => ($"GF{g + 1}", $"Group footer {g + 1}"),
                (2, false, 0) => ("RF", "Report footer"),
                (1, false, 0) => ("PF", "Page footer"),
                _ => null
            } : null;

            string id;
            string? label;
            if (mapped is { } info)
            {
                id = area.Sections.Length == 1 && section.Number == 0
                    ? info.Code
                    : $"{info.Code}.{section.Number + 1}";
                label = info.Label;
            }
            else
            {
                id = $"S{index + 1}";
                label = null;
            }
            if (!usedIds.Add(id))
            {
                id = $"S{index + 1}";
                usedIds.Add(id);
                label = null;
            }
            int? heightTwips = section.Height >= 0 ? section.Height : null;
            result[index] = new(id, label, section.Objects.Length, heightTwips);
        }
        return result;
    }

    internal static LegacyDatabase? Database(Storage storage, Encoding encoding)
    {
        if (!storage.TryOpenStream("Database (TLV)", out var stream)) return null;
        using (stream)
        {
            if (stream.Length > ReportDocument.MaxFileSize) throw MfcArchive.Invalid();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return LegacyDatabaseReader.Read(bytes, encoding);
        }
    }

    internal static bool EmptySectionStreams(Storage storage)
    {
        Span<byte> buffer = stackalloc byte[1024];
        long budget = ReportDocument.MaxFileSize;
        foreach (var entry in storage.EnumerateEntries())
        {
            if (!entry.Name.StartsWith("Contents SS ", StringComparison.OrdinalIgnoreCase)) continue;
            if (!storage.TryOpenStream(entry.Name, out var stream)) return false;
            using (stream)
            {
                if (stream.Length > budget) return false;
                budget -= stream.Length;
                for (long remaining = stream.Length; remaining > 0;)
                {
                    var part = buffer[..(int)Math.Min(buffer.Length, remaining)];
                    stream.ReadExactly(part);
                    if (part.IndexOfAnyExcept((byte)0) >= 0) return false;
                    remaining -= part.Length;
                }
            }
        }
        return true;
    }
}
