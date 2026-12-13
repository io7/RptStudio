using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>One entry of a stored formula's dependency list: the referenced name, then the
/// pool it resolves in and its index there. The bytes are kept exactly as stored.</summary>
internal sealed record FormulaDependency(string Name, byte[] Entry);

/// <summary>
/// A writable tag-119 formula wrapper. It holds one tag-118 body: a tag-113 definition, the
/// dependency list, the text and the formula options. Only the 8-byte header form with a
/// 32-bit length is accepted for the wrapper, the body and the definition.
/// </summary>
internal sealed class NativeFormula
{
    private const int HeaderSize = 8;
    private const byte WrapperTag = 119, BodyTag = 118, DefinitionTag = 113;
    internal const int MaxTextBytes = 65_534;

    public required int Ordinal { get; init; }
    public required TslvRecord Wrapper { get; init; }
    public required string Name { get; init; }
    public required string Text { get; init; }
    internal int TextStart { get; private init; }
    public required bool Basic { get; init; }
    internal string Syntax => Basic ? "Basic" : "Crystal";
    internal ReportFormula Expression => new(Text, Basic) { DefaultValuesForNulls = this.DefaultValuesForNulls == true };
    public required int Purpose { get; init; }
    public required byte ResultCode { get; init; }
    public bool HasNumberResult { get; private init; }
    public required IReadOnlyList<FormulaDependency> Dependencies { get; init; }
    private int dependenciesAt, textEnd, dialectAt = -1, nullTreatmentAt = -1, typeAt, sizeAt;
    // An unknown stored ordinal is preserved and cannot be changed in the editor.
    internal bool? DefaultValuesForNulls { get; private init; }
    private byte[] body = [];

    internal int End => Wrapper.StreamOffset + HeaderSize + Wrapper.Data.Length;

    /// <summary>Every tag-119 record takes an ordinal, whether or not this writer accepts it.</summary>
    internal static List<NativeFormula?> Read(byte[] payload, List<TslvRecord> records, int tag = WrapperTag)
    {
        var result = new List<NativeFormula?>();
        foreach (var wrapper in records.Where(r => r.Tag == tag))
            result.Add(TryRead(payload, wrapper, tag == 335 ? ~result.Count : result.Count));
        return result;
    }

    private static NativeFormula? TryRead(byte[] payload, TslvRecord wrapper, int ordinal)
    {
        var data = wrapper.Data;
        if (payload[wrapper.StreamOffset] != (0xf8 | (wrapper.Tag >> 8)) || payload[wrapper.StreamOffset + 1] != (byte)wrapper.Tag ||
            !IsLongHeader(data, 0, BodyTag, out int bodySize)) return null;
        byte[] body = new byte[bodySize];
        for (int i = 0; i < bodySize; i++) body[i] = (byte)(data[HeaderSize + i] ^ BodyTag);
        if (!IsLongHeader(body, 0, DefinitionTag, out int definitionSize)) return null;
        var record = new TslvRecord { Tag = BodyTag, Data = body };
        var definition = record.ParseChildren().FirstOrDefault();
        if (definition is not { Tag: DefinitionTag } || definition.Data.Length != definitionSize ||
            definition.ReadMutf8String(0, out int nameSize) is not { Length: > 0 } name) return null;
        int offset = HeaderSize + definitionSize, dependenciesAt = offset;
        if (body.Length - offset < 2) return null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(offset));
        offset += 2;
        var dependencies = new List<FormulaDependency>();
        for (int i = 0; i < count; i++)
        {
            int start = offset;
            if (!ReadString(body, ref offset, out string reference) || record.ReadOrdinal(ref offset) < 0 || body.Length - offset < 2)
                return null;
            offset += 2;
            dependencies.Add(new(reference, body[start..offset]));
        }
        if (body.Length - offset < 4) return null;
        int size = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(offset));
        if (size < 1 || size > body.Length - offset - 4 || body[offset + 3 + size] != 0) return null;
        string? text = record.ReadMutf8String(offset, out _);
        if (text == null || !FormulaString.Supported(text) || !FormulaString.Encode(text).AsSpan().SequenceEqual(body.AsSpan(offset + 4, size - 1))) return null;
        offset += 4 + size;
        int textEnd = offset;
        int purpose = record.ReadOrdinal(ref offset);
        if (purpose < 0 || nameSize >= definition.Data.Length || record.ReadOrdinal(ref offset) < 0 || body.Length - offset < 14) return null;
        offset += 14;
        int dialectAt = offset < body.Length ? offset : -1;
        int dialect = dialectAt >= 0 ? record.ReadOrdinal(ref offset) : 0;
        if (dialect is not (0 or 1)) return null;
        int nullAt = offset < body.Length ? offset : -1;
        int nullMode = nullAt < 0 ? 0 : record.ReadOrdinal(ref offset);
        return new NativeFormula { Ordinal = ordinal, Wrapper = wrapper, Purpose = purpose, ResultCode = definition.Data[nameSize], Name = name.TrimStart('@'), Text = text, Basic = dialect == 1,
            // The Number declaration stores type 6, width 8, empty description and byte length 8.
            HasNumberResult = definition.Data.AsSpan(nameSize).SequenceEqual((ReadOnlySpan<byte>)[6, 0, 8, 0, 0, 0, 1, 0, 0, 0, 0, 8]),
            typeAt = HeaderSize + nameSize, sizeAt = HeaderSize + definitionSize - 4,
            Dependencies = dependencies, dependenciesAt = dependenciesAt, textEnd = textEnd, dialectAt = dialectAt, nullTreatmentAt = nullAt,
            TextStart = wrapper.StreamOffset + 2 * HeaderSize + textEnd - size,
            DefaultValuesForNulls = nullMode switch { 0 => false, 1 => true, _ => null }, body = body };
    }

    internal static bool IsSupported(string text) =>
        text.All(c => c != '\0' && !char.IsSurrogate(c)) && Encoding.UTF8.GetByteCount(text) <= MaxTextBytes;

    private static bool IsLongHeader(byte[] data, int at, byte tag, out int size)
    {
        size = 0;
        if (data.Length - at < HeaderSize || data[at] != 0xf8 || data[at + 1] != tag) return false;
        size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at + 4));
        return size >= 0 && size <= data.Length - at - HeaderSize;
    }

    private static bool ReadString(byte[] data, ref int offset, out string text)
    {
        text = "";
        if (data.Length - offset < 4) return false;
        int size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
        if (size < 0 || size > data.Length - offset - 4) return false;
        if (size > 0) text = Encoding.UTF8.GetString(data, offset + 4, size - 1);
        offset += 4 + size;
        return true;
    }

    // Special fields without braces, such as RecordNumber, also enter the dependency list,
    // under a localized display name. They can be kept, but not added.
    private static readonly HashSet<string> SpecialFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagenumber", "pagenofm", "totalpagecount", "recordnumber", "groupnumber", "groupname", "groupselection",
        "recordselection", "printdate", "printtime", "datadate", "datatime", "modificationdate", "modificationtime",
        "reporttitle", "reportcomments", "filename", "fileauthor", "filecreationdate", "printtimezone", "datatimezone",
        "currentceusername", "currentceuserid", "currentceusertimezone", "contentlocale", "onfirstrecord", "onlastrecord",
        "drilldowngrouplevel", "rowcounter", "inrepeatedgroupheader"
    };

    internal static string NormalizeLineBreaks(string text) => text.ReplaceLineEndings("\r\n");

    // The parser treats a condition holding only blanks and comments as no condition.
    internal static bool IsCommentsOnly(string text, bool basic) =>
        text.Split('\n').Select(line => line.Trim()).All(t => t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal) ||
            (basic && (t.StartsWith('\'') || t.Equals("rem", StringComparison.OrdinalIgnoreCase) || t.StartsWith("rem ", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// Validate a replacement body in this formula's own dialect and derive its dependency list.
    /// Every stored dependency is kept. A new plain reference copies the entry another formula in
    /// the same design already stores for that name. New summaries and special fields are refused.
    /// </summary>
    internal IReadOnlyList<FormulaDependency> Revise(string text, IEnumerable<NativeFormula?> design)
    {
        string dialect = Basic ? "Basic" : "Crystal";
        if (!IsSupported(text)) throw new ArgumentException($"Use a formula of up to {MaxTextBytes} UTF-8 bytes without NUL or unpaired surrogate characters.");
        if (IsCommentsOnly(text, Basic))
            throw new ArgumentException("Enter a condition. RptStudio cannot remove a stored condition yet. The saved condition is unchanged.");
        var checks = FormulaEngine.CheckFormulas([new(text, Basic), new(Text, Basic)]);
        if (checks[0].Error is { } error) throw new ArgumentException($"The {dialect} formula is not valid: {error.TrimEnd('.')}. The saved condition is unchanged.");
        var before = checks[1];
        var summaries = before.References.Where(r => r.Summary != null)
            .Select(r => (r.Summary!, r.Name.ToLowerInvariant())).ToHashSet();
        var dependencies = Dependencies.ToList();
        var known = dependencies.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var donors = design.OfType<NativeFormula>().SelectMany(f => f.Dependencies)
            .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var reference in checks[0].References)
        {
            if (reference.Summary != null && !summaries.Contains((reference.Summary, reference.Name.ToLowerInvariant())))
                throw new ArgumentException($"RptStudio cannot add the summary {reference.Summary}({{{reference.Name}}}) to a stored condition yet. The saved condition is unchanged.");
            if (known.Contains(reference.Name)) continue;
            if (!donors.TryGetValue(reference.Name, out var donor))
                throw new ArgumentException($"{{{reference.Name}}} is not used by another formula in this report. RptStudio can add a reference only when the report already stores it. The saved condition is unchanged.");
            dependencies.Add(donor);
            known.Add(donor.Name);
        }
        var added = checks[0].Identifiers.Where(SpecialFields.Contains).Except(before.Identifiers, StringComparer.OrdinalIgnoreCase).ToArray();
        if (added.Length > 0)
            throw new ArgumentException($"RptStudio cannot add the special field {added[0]} to a stored condition yet. The saved condition is unchanged.");
        return dependencies;
    }

    /// <summary>Write the wrapper with new text and dependencies. Definition, options and the
    /// wrapper's own trailing fields keep their stored bytes.</summary>
    internal void Write(Stream output, byte[] payload, string text, IReadOnlyList<FormulaDependency> dependencies, bool? basic = null, (byte Code, int Width, int Bytes)? resultType = null, byte[]? wrapperTail = null, bool? defaultValuesForNulls = null)
    {
        if (dependencies.Count > ushort.MaxValue) throw new ArgumentException("The formula refers to too many fields.");
        using var revised = new MemoryStream();
        revised.Write(body, 0, dependenciesAt);
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(word, (ushort)dependencies.Count);
        revised.Write(word[..2]);
        foreach (var dependency in dependencies) revised.Write(dependency.Entry);
        byte[] encoded = FormulaString.Encode(text);
        BinaryPrimitives.WriteInt32BigEndian(word, encoded.Length + 1);
        revised.Write(word);
        revised.Write(encoded);
        revised.WriteByte(0);
        int optionsAt = checked((int)revised.Position);
        revised.Write(body, textEnd, body.Length - textEnd);
        byte[] newBody = revised.ToArray();
        if (resultType is { } result)
        {
            // The embedded Value record applies its own XOR mask within the decoded Formula.
            newBody[typeAt] = (byte)(result.Code ^ DefinitionTag);
            BinaryPrimitives.WriteUInt16BigEndian(newBody.AsSpan(typeAt + 1), (ushort)(result.Width ^ 0x7171));
            BinaryPrimitives.WriteInt32BigEndian(newBody.AsSpan(sizeAt), result.Bytes ^ 0x71717171);
        }
        // Keep both bytes of a stored long-form ordinal when changing its low value.
        int OrdinalByte(int at) => optionsAt + at - textEnd + (body[at] >= 128 ? 1 : 0);
        if (basic is { } syntax && syntax != Basic)
        {
            byte value = syntax ? (byte)1 : (byte)0;
            if (dialectAt < 0) newBody = [..newBody, value];
            else newBody[OrdinalByte(dialectAt)] = value;
        }

        if (defaultValuesForNulls is bool useDefaults && useDefaults != DefaultValuesForNulls)
        {
            if (!DefaultValuesForNulls.HasValue) throw new ArgumentException("This stored null treatment is not editable.");
            byte value = useDefaults ? (byte)1 : (byte)0;
            if (nullTreatmentAt >= 0) newBody[OrdinalByte(nullTreatmentAt)] = value;
            else
            {
                if (dialectAt < 0 && basic != true) newBody = [..newBody, 0];
                newBody = [..newBody, value];
            }
        }
        var data = Wrapper.Data;
        int oldBody = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4));
        int tail = HeaderSize + oldBody;
        var trailer = wrapperTail == null ? data.AsSpan(tail) : wrapperTail.AsSpan();
        int wrapperSize = HeaderSize + newBody.Length + trailer.Length;
        byte mask = (byte)Wrapper.Tag;
        output.Write(payload, Wrapper.StreamOffset, 4); // tag, flags and schema
        BinaryPrimitives.WriteInt32BigEndian(word, wrapperSize);
        output.Write(word);
        Span<byte> bodyHeader = stackalloc byte[HeaderSize];
        data.AsSpan(0, 4).CopyTo(bodyHeader);
        BinaryPrimitives.WriteInt32BigEndian(bodyHeader[4..], newBody.Length);
        foreach (byte b in bodyHeader) output.WriteByte((byte)(b ^ mask));
        foreach (byte b in newBody) output.WriteByte((byte)(b ^ BodyTag ^ mask));
        foreach (byte b in trailer) output.WriteByte((byte)(b ^ mask));
    }
}

/// <summary>An editable conditional formatting formula on an object or section.</summary>
public sealed record FormatRule(string Id, string Property, string Label, string Formula, string Syntax)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DefaultValuesForNulls { get; init; }
    internal bool Shared { get; init; }

    // Inline edits replace a formula in place. The Format Editor can detach a shared hook.
    internal static IReadOnlyList<FormatRule>? InlineRules(IReadOnlyList<FormatRule>? rules)
    {
        if (rules == null || !rules.Any(rule => rule.Shared)) return rules;
        var owned = rules.Where(rule => !rule.Shared).ToArray();
        return owned.Length == 0 ? null : owned;
    }

    internal ReportFormula Expression => new(Formula, Syntax == "Basic") { DefaultValuesForNulls = this.DefaultValuesForNulls };
}

internal sealed record NativeFormatRule(string Id, string Property, string Label, NativeFormula Formula)
{
    internal FormatRule Describe(bool shared) => new(Id, Property, Label, Formula.Text, Formula.Syntax)
        { DefaultValuesForNulls = Formula.DefaultValuesForNulls == true, Shared = shared };
}

/// <summary>Conditional formulas attached to properties of placed objects and sections.</summary>
internal static class NativeConditions
{
    private const int ObjectProperties = 253, ObjectPropertiesInner = 252;
    private const int SectionProperties = 255, SectionPropertiesInner = 254;
    private const int FontColorProperties = 257, FontColorPropertiesInner = 256;
    private const int BorderProperties = 237, BorderPropertiesInner = 236;

    internal static Dictionary<int, int> CountUses(List<TslvRecord> records)
    {
        var uses = new Dictionary<int, int>();
        foreach (var record in records)
        {
            if (record.Tag == 163)
                foreach (int ordinal in NativeSubreportFormat.ReferencedFormulas(record))
                    uses[ordinal] = uses.GetValueOrDefault(ordinal) + 1;
            int inner = record.Tag switch
            {
                ObjectProperties => ObjectPropertiesInner,
                SectionProperties => SectionPropertiesInner,
                FontColorProperties => FontColorPropertiesInner,
                BorderProperties => BorderPropertiesInner,
                239 or 241 or 243 or 245 or 247 or 249 or 251 => record.Tag - 1,
                _ => -1
            };
            if (inner < 0) continue;
            foreach (var (_, _, ordinal) in Hooks(record, inner)) uses[ordinal] = uses.GetValueOrDefault(ordinal) + 1;
        }
        return uses;
    }

    private static NativeFormula? Resolve(int ordinal, string hookName, IReadOnlyList<NativeFormula?> formulas) =>
        ordinal >= 0 && ordinal < formulas.Count && formulas[ordinal] is { } formula &&
        string.Equals(formula.Name, hookName, StringComparison.OrdinalIgnoreCase) ? formula : null;

    /// <summary>Look up Suppress by its stored ordinal and name, including shared conditions.</summary>
    internal static Dictionary<ControlRecord, NativeFormula> ReadSuppression(List<TslvRecord> records,
        IEnumerable<ControlRecord> controls, IReadOnlyList<NativeFormula?> formulas)
    {
        var result = new Dictionary<ControlRecord, NativeFormula>();
        foreach (var control in controls)
        {
            int at = records.FindIndex(control.Start, Math.Max(0, Math.Min(control.End, records.Count) - control.Start), r => r.Tag == ObjectProperties);
            if (at < 0) continue;
            var hook = Hooks(records[at], ObjectPropertiesInner, formulaPoolOnly: true).FirstOrDefault(h => h.Entry == 0);
            if (hook.Name != null && Resolve(hook.Ordinal, hook.Name, formulas) is { } formula)
                result[control] = formula;
        }
        return result;
    }

    /// <summary>Editable font and color conditional formatting rules on placed controls.</summary>
    internal static Dictionary<ControlRecord, List<NativeFormatRule>> ReadObjectFormatRules(ReportDefinitionPart part)
    {
        var records = part.Records;
        var result = new Dictionary<ControlRecord, List<NativeFormatRule>>();
        foreach (var control in part.Controls)
        {
            var rules = new List<NativeFormatRule>();
            var objectRecords = control.FormatRecords(records);
            if (control.TextElements != null) objectRecords = objectRecords.TakeWhile(r => r.Tag != 192);
            var formats = objectRecords.ToLookup(r => r.Tag);
            void Add(int tag, int inner, int slot, string property, string label)
            {
                var record = formats[tag].FirstOrDefault();
                if (tag == 249)
                {
                    if (part.FieldType(control) is not { } type || type > 7) return;
                    record = NumberDisplay.Select(formats[tag], type);
                }
                if (record == null) return;
                var hook = Hooks(record, inner, formulaPoolOnly: true).FirstOrDefault(h => h.Entry == slot);
                if (hook.Name != null && Resolve(hook.Ordinal, hook.Name, part.Formulas) is { } formula)
                    rules.Add(new(control.Id + "#" + property, property, label, formula));
            }
            foreach (var property in FormatProperties.Specs.Where(p => p.Slot >= 0 && p.Key != "Suppress"))
                Add(property.Tag, property.Tag - 1, property.Slot, property.Key, property.Label == "Style" ? "Font style" : property.Label);
            if (rules.Count > 0) result[control] = rules;
        }
        return result;
    }

    internal readonly record struct AreaPagingFlags(bool NewPageBefore, bool NewPageAfter);

    internal static Dictionary<int, TslvRecord> SectionFormats(List<TslvRecord> records)
    {
        var formats = new Dictionary<int, TslvRecord>();
        int index = -1;
        bool inside = false;
        foreach (var record in records)
        {
            if (TslvRecord.IsSectionStart(record.Tag)) { index++; inside = true; }
            else if (TslvRecord.IsSectionEnd(record.Tag)) inside = false;
            else if (inside && record.Tag == SectionProperties) { formats[index] = record; inside = false; }
        }
        return formats;
    }

    internal static Dictionary<int, AreaPagingFlags> AreaPaging(List<TslvRecord> records)
    {
        var result = new Dictionary<int, AreaPagingFlags>();
        int sectionIndex = -1;
        int i = 0;
        while (i < records.Count)
        {
            int pairTag = records[i].Tag;
            if (pairTag is not (130 or 132 or 134 or 136))
            {
                i++;
                continue;
            }
            int pairEnd = pairTag + 1;
            i++;
            while (i < records.Count && records[i].Tag != pairEnd)
            {
                if (records[i].Tag != 138)
                {
                    i++;
                    continue;
                }
                i++;
                if (i < records.Count && records[i].Tag == 156) i++;
                bool areaBefore = false, areaAfter = false;
                if (i < records.Count && records[i].Tag == SectionProperties)
                {
                    (areaBefore, areaAfter) = ReadAreaNewPage(records[i]);
                    i++;
                }
                int first = -1, last = -1;
                int firstTag = 0, lastTag = 0;
                while (i < records.Count && records[i].Tag != 139 && records[i].Tag != pairEnd)
                {
                    int tag = records[i].Tag;
                    if (TslvRecord.IsSectionStart(tag))
                    {
                        sectionIndex++;
                        if (first < 0) { first = sectionIndex; firstTag = tag; }
                        last = sectionIndex; lastTag = tag;
                        int sectionEnd = tag + 1;
                        i++;
                        while (i < records.Count && records[i].Tag != sectionEnd && records[i].Tag != 139 && records[i].Tag != pairEnd)
                            i++;
                        if (i < records.Count && records[i].Tag == sectionEnd) i++;
                        continue;
                    }
                    i++;
                }
                if (first >= 0)
                {
                    // Crystal stores New Page Before on Report Header and New Page After on Report Footer
                    // and Page Footer by default; Page Header and Page Footer do not trigger report page breaks.
                    bool before = areaBefore && firstTag is 143 or 149 or 151 or 153;
                    bool after = areaAfter && lastTag is 141 or 149 or 151 or 153;
                    if (before)
                        result[first] = result.TryGetValue(first, out var cur) ? cur with { NewPageBefore = true } : new(true, false);
                    if (after)
                        result[last] = result.TryGetValue(last, out var cur) ? cur with { NewPageAfter = true } : new(false, true);
                }
                if (i < records.Count && records[i].Tag == 139) i++;
            }
            if (i < records.Count && records[i].Tag == pairEnd) i++;
        }
        return result;
    }

    private static (bool Before, bool After) ReadAreaNewPage(TslvRecord areaProps)
    {
        var inner = areaProps.ParseChildren().FirstOrDefault(c => c.Tag == SectionPropertiesInner);
        if (inner is null || inner.Data.Length < 13) return (false, false);
        var d = inner.Data;
        if (d[3] != 0 || d[4] != 0) return (false, false);
        return (d[9] != 0 || d[10] != 0, d[11] != 0 || d[12] != 0);
    }

    internal static Dictionary<int, List<NativeFormatRule>> ReadSectionFormatRules(Dictionary<int, TslvRecord> formats,
        string scope, IReadOnlyList<NativeFormula?> formulas)
    {
        var result = new Dictionary<int, List<NativeFormatRule>>();
        foreach (var (sectionIndex, record) in formats)
        {
            var rules = new List<NativeFormatRule>();
            string sectionId = "s" + scope + ":" + sectionIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var (entry, name, ordinal) in Hooks(record, SectionPropertiesInner, formulaPoolOnly: true))
            {
                if (Resolve(ordinal, name, formulas) is not { } formula) continue;
                if (entry == 0) rules.Add(new(sectionId + "#SectionSuppress", "SectionSuppress", "Section suppress", formula));
                else if (entry == 2) rules.Add(new(sectionId + "#NewPageBefore", "NewPageBefore", "New page before", formula));
                else if (entry == 3) rules.Add(new(sectionId + "#NewPageAfter", "NewPageAfter", "New page after", formula));
                else if (entry == 4) rules.Add(new(sectionId + "#KeepSectionTogether", "KeepSectionTogether", "Keep together", formula));
                else if (entry == 5) rules.Add(new(sectionId + "#SuppressBlankSection", "SuppressBlankSection", "Suppress blank section", formula));
                else if (entry == 6) rules.Add(new(sectionId + "#ResetPageNumberAfter", "ResetPageNumberAfter", "Reset page number after", formula));
                else if (entry == 7) rules.Add(new(sectionId + "#PrintAtBottom", "PrintAtBottom", "Print at bottom of page", formula));
                else if (entry == 8) rules.Add(new(sectionId + "#Underlay", "Underlay", "Underlay following sections", formula));
                else if (entry == 9) rules.Add(new(sectionId + "#SectionBackColor", "SectionBackColor", "Section background color", formula));
            }
            if (rules.Count > 0) result[sectionIndex] = rules;
        }
        return result;
    }

    // See ExtractFormulaHookEntries in the vendored parser: after the inner child, each entry is a
    // property formula's name and three trailer bytes whose last two give its ordinal.
    internal static IEnumerable<(int Entry, string Name, int Ordinal)> Hooks(TslvRecord properties, int innerTag, bool formulaPoolOnly = false)
    {
        var inner = properties.ParseChildren().FirstOrDefault(c => c.Tag == innerTag);
        if (inner is null) yield break;
        int pos = 8 + inner.Data.Length;
        for (int entry = 0; ; entry++)
        {
            string? name = properties.ReadMutf8String(pos, out int consumed);
            if (consumed <= 0 || name is null) yield break;
            int trailer = pos + consumed;
            pos += consumed + 3;
            if (name.Length == 0 || trailer + 2 >= properties.Data.Length || formulaPoolOnly && properties.Data[trailer] != 1) continue;
            yield return (entry, name.TrimStart('@'), (short)((properties.Data[trailer + 1] << 8) | properties.Data[trailer + 2]));
        }
    }
}
