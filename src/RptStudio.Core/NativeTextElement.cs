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
    internal required TslvRecord Run { get; init; }
    /// <summary>The payload offset after the record that closes this element.</summary>
    internal required int End { get; init; }

    // One paragraph from its opening record (192) to the end of its closing record (193).
    // Runs lie from Open to Close. Known is false when another record lies between them.
    internal sealed record Span(int Start, int Open, int Close, int End, bool Known);

    // The elements of a text object that no single style describes: one with an embedded
    // field, or a paragraph of several runs. A caption in one style per line has none.
    internal static IReadOnlyList<NativeTextElement>? Read(byte[] payload, List<TslvRecord> records, ControlRecord control) =>
        ReadAll(payload, records, control.Start, control.End, control.Id) is var (elements, paragraphs) &&
        paragraphs.Count > 0 && (elements.Any(e => e.IsField) || elements.DistinctBy(e => e.Paragraph).Count() < elements.Count) ? elements : null;

    internal static (List<NativeTextElement> Elements, List<Span> Paragraphs)? ReadAll(byte[] payload, List<TslvRecord> records,
        int start, int end, string id)
    {
        var result = new List<NativeTextElement>();
        var paragraphs = new List<Span>();
        int opened = -1;
        bool known = true;
        for (int i = start + 1; i < end; i++)
        {
            var record = records[i];
            if (record.Tag == 192) { if (opened >= 0) return null; opened = i; known = true; }
            else if (record.Tag == 193)
            {
                if (opened < 0) return null;
                paragraphs.Add(new(records[opened].StreamOffset, records[opened + 1].StreamOffset, record.StreamOffset, records[i + 1].StreamOffset, known));
                opened = -1;
            }
            else if (record.Tag is 194 or 196)
            {
                bool field = record.Tag == 196;
                if (opened < 0 || i + 4 >= end || records[i + 1].Tag != 257 ||
                    records[i + 2].Tag != 8 || records[i + 3].Tag != 258 ||
                    FontRecord.Read(payload, records[i + 2], id) is not { } face) return null;
                string? value = field ? record.ReadMutf8String(0, out _)
                    : TextRecord.AtString(payload, record, 0, id, caption: true, NativeTextContent.MaxLength)?.Text;
                if (value == null || field && value.Length == 0) return null;
                int first = i;
                i += 4;
                if (field && records[i].Tag == 234)
                {
                    // The embedded value's own number/date/etc. format block ends at 235.
                    while (++i < end && records[i].Tag is not (192 or 193 or 194 or 196 or 197 or 235)) { }
                    if (i >= end || records[i++].Tag != 235) return null;
                }
                if (i >= end || records[i].Tag != record.Tag + 1) return null;
                result.Add(new(result.Count, paragraphs.Count, field ? "{" + value + "}" : value, field, records[first + 1], face)
                    { Run = record, End = records[i + 1].StreamOffset });
            }
            else known = false;
        }
        return opened < 0 ? (result, paragraphs) : null;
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
