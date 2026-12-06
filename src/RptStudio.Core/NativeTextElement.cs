using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.FormatProperties;

namespace RptStudio.Core;

public sealed record LayoutTextElement(int Index, int Paragraph, string Text, bool IsField, ReportFont Font, string? Color)
{
    internal IReadOnlyList<FormatRule> FontRules { get; init; } = [];
}

// Crystal stores a separate font and condition table inside every literal or embedded
// field. An ordinal identifies the occurrence even when the same field appears twice.
internal sealed record NativeTextElement(int Index, int Paragraph, string Text, bool IsField, TslvRecord FontColor, FontRecord Face)
{
    internal static IReadOnlyList<NativeTextElement>? Read(byte[] payload, List<TslvRecord> records, ControlRecord control)
    {
        if (records.FindIndex(control.Start, control.End - control.Start, r => r.Tag == 196) < 0) return null;
        var result = new List<NativeTextElement>();
        int paragraph = -1;
        bool inParagraph = false;
        for (int i = control.Start + 1; i < control.End; i++)
        {
            var record = records[i];
            if (record.Tag == 192) { if (inParagraph) return null; paragraph++; inParagraph = true; }
            else if (record.Tag == 193) { if (!inParagraph) return null; inParagraph = false; }
            else if (record.Tag is 194 or 196)
            {
                bool field = record.Tag == 196;
                if (!inParagraph || i + 4 >= control.End || records[i + 1].Tag != 257 ||
                    records[i + 2].Tag != 8 || records[i + 3].Tag != 258 ||
                    FontRecord.Read(payload, records[i + 2], control.Id) is not { } face) return null;
                string? value = field ? record.ReadMutf8String(0, out _) : TextRecord.AtString(payload, record, 0, control.Id, caption: true)?.Text;
                if (value == null || field && value.Length == 0) return null;
                result.Add(new(result.Count, paragraph, field ? "{" + value + "}" : value, field, records[i + 1], face));
                i += 4;
                if (field && records[i].Tag == 234)
                {
                    // The embedded value's own number/date/etc. format block ends at 235.
                    while (++i < control.End && records[i].Tag is not (192 or 193 or 194 or 196 or 197 or 235)) { }
                    if (i >= control.End || records[i++].Tag != 235) return null;
                }
                if (i >= control.End || records[i].Tag != record.Tag + 1) return null;
            }
        }
        return !inParagraph && result.Any(e => e.IsField) ? result : null;
    }

    internal IEnumerable<ObjectFormatting.Entry> Entries(ReportDefinitionPart part, bool inspectAvailableFormulas = true)
    {
        if (Block.Read(part, FontColor) is not { } block) yield break;
        bool canCreate = inspectAvailableFormulas && IsField && ReportScripts.Pool(part) is { Count: < short.MaxValue };
        foreach (var spec in Specs.Where(s => s.Tag == 257))
        {
            string? fallback = ObjectFormatting.FontValue(Face.Format, spec.Key);
            if (ObjectFormatting.Describe(part, spec, block, canCreate, "Font", fallback) is not { } entry) continue;
            // A literal may contain a dormant saved hook. The native editor offers only
            // fixed formatting for its text and preserves that hook when a literal changes.
            if (!IsField) entry = entry with { Stored = null, Property = entry.Property with {
                ResultType = null, Formula = null, Syntax = null, DefaultValuesForNulls = null } };
            yield return entry with { ElementFont = Face };
        }
    }

    internal LayoutTextElement Describe(ReportDefinitionPart part, string owner)
    {
        var entries = Entries(part, inspectAvailableFormulas: false).ToArray();
        return new(Index, Paragraph, Text, IsField, Face.Format, entries.FirstOrDefault(e => e.Spec.Key == "FontColor")?.Property.Value)
        {
            FontRules = entries.Where(e => e.Stored != null).Select(e =>
                new NativeFormatRule(owner + "#" + Index + "." + e.Spec.Key, e.Spec.Key, e.Property.Label, e.Stored!)
                    .Describe(part.IsShared(e.Stored!))).ToArray()
        };
    }
}
