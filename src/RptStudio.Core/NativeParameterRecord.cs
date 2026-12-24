using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>
/// A tag-122 parameter definition (schema 0x0701), split into its fields with the exact decoded bytes of each. An edit
/// replaces only the fields whose meaning changes, so an unchanged definition writes the same bytes.
/// Layout: evidence/R-004/tag122-layout.md, section 2.
/// </summary>
internal sealed class NativeParameterRecord
{
    internal const int Tag = 122, Schema = 0x0701;
    private const byte HeaderTag = 113;
    private enum Field { Header, Id, Prompt, Fixed, Source, ValueType, Values, Limits, Mask, Bounds, Kind, Flags, Name, Options, Descriptions, Gap, Link, Tail }
    private static readonly Field[] Fields = Enum.GetValues<Field>();
    private const int JulianDayOffset = 1_721_425, ZeroDay = 2_415_018; // Crystal day numbers; ZeroDay is 1899-12-30
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static readonly IReadOnlyDictionary<string, (byte Code, int Width, int Bytes)> Native = new Dictionary<string, (byte, int, int)>
    {
        ["Number"] = (6, 8, 8), ["Currency"] = (7, 8, 8), ["Boolean"] = (8, 2, 2), ["Date"] = (9, 4, 4),
        ["Time"] = (10, 4, 4), ["String"] = (11, 255, 131_070), ["DateTime"] = (15, 8, 8)
    };

    private readonly Dictionary<Field, byte[]> fields;
    private Header header;
    internal string Name => header.Name;
    internal string Type { get; private init; } = "";
    internal int Id { get; private init; }
    internal string Source { get; private init; } = "";
    internal string Link { get; private init; } = "";
    /// <summary>The definition as the dialog shows it, without the PromptManager parts (default value, panel).</summary>
    internal ParameterDefinition Definition { get; private init; } = null!;
    internal bool Nullable { get; private init; }

    private readonly record struct Header(string Name, byte Code, int Width, string Text, int Bytes);

    private NativeParameterRecord(Dictionary<Field, byte[]> fields, Header header) => (this.fields, this.header) = (fields, header);

    internal byte[] Frame() => NativeFieldPool.Frame(Tag, Schema, Data());

    internal byte[] Data() => Fields.SelectMany(f => fields[f]).ToArray();

    /// <summary>Read a schema 0x0701 definition whose every field this writer knows, or null.</summary>
    internal static NativeParameterRecord? Read(TslvRecord record)
    {
        if (record.Tag != Tag || record.Schema != Schema) return null;
        var data = record.Data;
        var parts = new Dictionary<Field, byte[]>();
        try
        {
            if (data.Length < 8 || data[0] != 0xf8 || data[1] != HeaderTag || data[2] != 7 || data[3] != 0) return null;
            int headerSize = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4));
            if (headerSize < 0 || headerSize > data.Length - 8) return null;
            byte[] head = data.AsSpan(8, headerSize).ToArray();
            for (int i = 0; i < head.Length; i++) head[i] ^= HeaderTag;
            int h = 0;
            string name = ReadString(head, ref h);
            byte code = head[h++];
            int width = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(h));
            h += 2;
            string text = ReadString(head, ref h);
            int bytes = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(h));
            if (h + 4 != head.Length || !Native.Any(n => n.Value.Code == code)) return null;
            string type = Native.First(n => n.Value.Code == code).Key;
            int at = 8 + headerSize;
            parts[Field.Header] = data[..at];
            int Take(Field field, int start, int end) { parts[field] = data[start..end]; return end; }
            int id = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
            at = Take(Field.Id, at, at + 2);
            int start = at;
            string prompt = ReadString(data, ref at);
            Take(Field.Prompt, start, at);
            at = Take(Field.Fixed, at, at + 2);
            start = at;
            string source = ReadString(data, ref at);
            at = Take(Field.Source, start, at + 3);
            start = at;
            int ordinal = data[at] < 128 ? data[at++] : ((data[at++] & 127) << 8) | data[at++];
            Take(Field.ValueType, start, at);
            if (ordinal != code) return null;
            start = at;
            int count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
            at += 2;
            var values = new List<string>();
            for (int i = 0; i < count; i++)
            {
                int size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
                at += 4;
                // A null list value (length 0) is not shown by the dialog.
                if (size <= 0) return null;
                if (code == 11)
                {
                    values.Add(ReadString(data, ref at));
                    // SP40's size counts UTF-16 code units + 1 (see EncodeValue).
                    if (size != values[^1].Length + 1) return null;
                }
                else
                {
                    if (size != Native[type].Bytes || at + size > data.Length) return null;
                    values.Add(DecodeValue(code, data.AsSpan(at, size)));
                    at += size;
                }
            }
            Take(Field.Values, start, at);
            bool hasLimit = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at)) != 0;
            double max = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(at + 2)), min = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(at + 10));
            at = Take(Field.Limits, at, at + 18);
            start = at;
            string mask = ReadString(data, ref at);
            Take(Field.Mask, start, at);
            byte[] bounds = data[at..(at + 32)];
            at = Take(Field.Bounds, at, at + 32);
            start = at;
            if (data[at++] >= 128) at++;
            Take(Field.Kind, start, at);
            var flags = new int[8];
            for (int i = 0; i < 8; i++) flags[i] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 2 * i));
            at = Take(Field.Flags, at, at + 16);
            start = at;
            if (ReadString(data, ref at) != name) return null;
            Take(Field.Name, start, at);
            byte[] options = data[at..(at + 8)];
            at = Take(Field.Options, at, at + 8);
            start = at;
            var descriptions = new List<string>();
            for (int i = 0; i < count; i++) descriptions.Add(ReadString(data, ref at));
            Take(Field.Descriptions, start, at);
            start = at;
            at++;
            ReadString(data, ref at);
            Take(Field.Gap, start, at);
            start = at;
            string link = ReadString(data, ref at);
            Take(Field.Link, start, at);
            // The identity check below also rejects an unknown extension after the four-byte tail.
            if (at + 4 > data.Length) return null;
            bool optional = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 2)) != 0;
            Take(Field.Tail, at, at + 4);
            bool discrete = flags[3] != 0, range = flags[4] != 0;
            if (!discrete && !range) return null;
            string? Bound(bool upper) => type switch
            {
                "Number" or "Currency" => (upper ? max : min).ToString("R", Invariant),
                "Date" => Day(BinaryPrimitives.ReadInt32BigEndian(bounds.AsSpan(upper ? 4 : 0))),
                "Time" => Seconds(BinaryPrimitives.ReadInt32BigEndian(bounds.AsSpan(upper ? 12 : 8))),
                "DateTime" => Day(BinaryPrimitives.ReadInt32BigEndian(bounds.AsSpan(upper ? 24 : 16))) + "T" +
                    Seconds(BinaryPrimitives.ReadInt32BigEndian(bounds.AsSpan(upper ? 28 : 20))),
                _ => null
            };
            bool lengths = type == "String" && hasLimit;
            if (lengths && (min != Math.Floor(min) || max != Math.Floor(max) || min < 0 || max > int.MaxValue)) return null;
            var definition = new ParameterDefinition
            {
                Name = name, Type = type, PromptText = prompt,
                DescriptionOnly = BinaryPrimitives.ReadUInt16BigEndian(options.AsSpan(3)) != 0,
                Optional = optional, AllowCustomValues = flags[1] == 0, AllowMultipleValues = flags[2] != 0,
                ValueKind = discrete && range ? "DiscreteAndRange" : range ? "Range" : "Discrete",
                Values = values.Select((v, i) => new ParameterListValue(v, descriptions[i].Length == 0 ? null : descriptions[i])).ToArray(),
                MinLength = lengths ? (int)min : null, MaxLength = lengths ? (int)max : null, EditMask = mask,
                MinValue = hasLimit ? Bound(false) : null, MaxValue = hasLimit ? Bound(true) : null
            };
            var parsed = new NativeParameterRecord(parts, new Header(name, code, width, text, bytes))
            {
                Type = type, Id = id, Source = source, Link = link, Definition = definition, Nullable = flags[0] != 0
            };
            // Only a record this class writes back identically is editable.
            return parsed.Data().AsSpan().SequenceEqual(data) ? parsed : null;
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or InvalidDataException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static readonly UTF8Encoding Strict = new(false, true);

    private static string ReadString(byte[] data, ref int at)
    {
        int size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
        if (size < 1 || size > data.Length - at - 4 || data[at + 3 + size] != 0) throw new InvalidDataException("Unexpected string.");
        string text = Strict.GetString(data, at + 4, size - 1);
        at += 4 + size;
        return text;
    }

    internal static byte[] String(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        var result = new byte[bytes.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(result, bytes.Length + 1);
        bytes.CopyTo(result, 4);
        return result;
    }

    private static byte[] UInt16(int value) { var b = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, checked((ushort)value)); return b; }
    private static byte[] Int32(int value) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); return b; }
    private static byte[] Double(double value) { var b = new byte[8]; BinaryPrimitives.WriteDoubleBigEndian(b, value); return b; }

    // ---- Values -------------------------------------------------------------------------------------------------

    private static string DecodeValue(byte code, ReadOnlySpan<byte> value) => code switch
    {
        6 or 7 => Hundredths(BinaryPrimitives.ReadDoubleBigEndian(value)),
        8 => BinaryPrimitives.ReadUInt16BigEndian(value) != 0 ? "true" : "false",
        9 => Day(BinaryPrimitives.ReadInt32BigEndian(value)),
        10 => Seconds(BinaryPrimitives.ReadInt32BigEndian(value)),
        15 => Day(BinaryPrimitives.ReadInt32BigEndian(value)) + "T" + Seconds(BinaryPrimitives.ReadInt32BigEndian(value[4..])),
        _ => throw new InvalidDataException("Unknown parameter type.")
    };

    /// <summary>The number text that a list value reads back as after it is stored, times 100, as a double.</summary>
    internal static string StoredNumber(string canonical) => Hundredths(double.Parse(canonical, Invariant) * 100);

    // List numbers are stored times 100. Show the shortest number that stores the same bytes again.
    private static string Hundredths(double stored)
    {
        if (!double.IsFinite(stored)) throw new InvalidDataException("A stored number is not finite.");
        double value = stored / 100;
        for (int digits = 1; digits <= 17; digits++)
        {
            double shown = double.Parse(value.ToString("G" + digits.ToString(Invariant), Invariant), Invariant);
            if (shown * 100 == stored) return shown.ToString("R", Invariant);
        }
        return value.ToString("R", Invariant);
    }

    private static string Day(int day) =>
        DateOnly.FromDayNumber(day - JulianDayOffset).ToString("yyyy-MM-dd", Invariant);

    private static string Seconds(int seconds) =>
        seconds is >= 0 and < 86_400 ? TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(seconds)).ToString("HH:mm:ss", Invariant)
            : throw new InvalidDataException("A stored time is out of range.");

    private static int DayNumber(string date) => DateOnly.ParseExact(date[..10], "yyyy-MM-dd", Invariant).DayNumber + JulianDayOffset;

    private static int SecondOfDay(string time)
    {
        var t = TimeOnly.ParseExact(time, "HH:mm:ss", Invariant);
        return t.Hour * 3600 + t.Minute * 60 + t.Second;
    }

    private static byte[] EncodeValue(string type, string value) => type switch
    {
        // SP40 sizes a String list value in UTF-16 code units + 1, not in the UTF-8 bytes that follow
        // (uni_sap.rpt in evidence/review-138-ee95b91: Tromsø 7, Bærum 6, 日本 3).
        "String" => [.. Int32(value.Length + 1), .. String(value)],
        "Number" or "Currency" => [.. Int32(8), .. Double(double.Parse(value, Invariant) * 100)],
        "Boolean" => [.. Int32(2), .. UInt16(value == "true" ? 1 : 0)],
        "Date" => [.. Int32(4), .. Int32(DayNumber(value))],
        "Time" => [.. Int32(4), .. Int32(SecondOfDay(value))],
        _ => [.. Int32(8), .. Int32(DayNumber(value)), .. Int32(SecondOfDay(value[11..]))]
    };

    // ---- Writing ------------------------------------------------------------------------------------------------

    /// <summary>Fields that the dialog does not set: kept from the stored record, or SP40's values for a new one.</summary>
    private sealed record Context(int Id, string Link, Header? Stored, byte[] Fixed, byte[] Source, byte[] Kind, int[] Flags, byte[] Options, byte[] Gap, byte[] Tail)
    {
        // Values of every SP40-created parameter seen (probes a, b, g): no source field, not nullable, flag 7 set.
        internal static Context New(int id, string link) => new(id, link, null, [0, 0], [0, 0, 0, 1, 0, 0, 0xff, 0xff], [0],
            [0, 0, 0, 0, 0, 0, 0, 1], new byte[8], [0, 0, 0, 0, 1, 0], [0, 0, 0, 0]);
    }

    private Context Keep()
    {
        var flags = new int[8];
        for (int i = 0; i < 8; i++) flags[i] = BinaryPrimitives.ReadUInt16BigEndian(fields[Field.Flags].AsSpan(2 * i));
        return new(Id, Link, header, fields[Field.Fixed], fields[Field.Source], fields[Field.Kind], flags, fields[Field.Options], fields[Field.Gap], fields[Field.Tail]);
    }

    private static (Dictionary<Field, byte[]> Fields, Header Header) Build(ParameterDefinition d, Context c)
    {
        var (code, width, bytes) = Native[d.Type];
        // A type keeps its stored declaration widths; a new type takes SP40's.
        var head = c.Stored is { } stored && stored.Code == code ? stored with { Name = d.Name } : new Header(d.Name, code, width, "", bytes);
        byte[] declaration = [.. String(head.Name), head.Code, .. UInt16(head.Width), .. String(head.Text), .. Int32(head.Bytes)];
        var parts = new Dictionary<Field, byte[]>
        {
            [Field.Header] = [0xf8, HeaderTag, 7, 0, .. Int32(declaration.Length), .. declaration.Select(b => (byte)(b ^ HeaderTag))],
            [Field.Id] = UInt16(c.Id),
            [Field.Prompt] = String(d.PromptText),
            [Field.Fixed] = c.Fixed,
            [Field.Source] = c.Source,
            [Field.ValueType] = [code],
            [Field.Values] = [.. UInt16(d.Values.Count), .. d.Values.SelectMany(v => EncodeValue(d.Type, v.Value))],
            [Field.Mask] = String(d.EditMask),
            [Field.Kind] = c.Kind,
            [Field.Name] = String(d.Name),
            [Field.Descriptions] = d.Values.SelectMany(v => String(v.Description ?? "")).ToArray(),
            [Field.Gap] = c.Gap,
            [Field.Link] = String(c.Link)
        };
        bool limited = d.MinLength.HasValue || d.MinValue != null;
        double max = 0, min = 0;
        if (d.Type == "String" && d.MinLength is int shortest) (max, min) = (d.MaxLength!.Value, shortest);
        if (d.Type is "Number" or "Currency" && d.MinValue != null)
            (max, min) = (double.Parse(d.MaxValue!, Invariant), double.Parse(d.MinValue, Invariant));
        parts[Field.Limits] = [.. UInt16(limited ? 1 : 0), .. Double(max), .. Double(min)];
        var bounds = Enumerable.Repeat((byte)0xff, 32).ToArray();
        void Put(int at, int value) => BinaryPrimitives.WriteInt32BigEndian(bounds.AsSpan(at), value);
        if (d.Type == "Date")
        {
            Put(0, d.MinValue == null ? ZeroDay : DayNumber(d.MinValue));
            Put(4, d.MaxValue == null ? ZeroDay : DayNumber(d.MaxValue));
        }
        else if (d.Type == "Time")
        {
            Put(8, d.MinValue == null ? 0 : SecondOfDay(d.MinValue));
            Put(12, d.MaxValue == null ? 0 : SecondOfDay(d.MaxValue));
        }
        else if (d.Type == "DateTime")
        {
            Put(16, d.MinValue == null ? ZeroDay : DayNumber(d.MinValue));
            Put(20, d.MinValue == null ? 0 : SecondOfDay(d.MinValue[11..]));
            Put(24, d.MaxValue == null ? ZeroDay : DayNumber(d.MaxValue));
            Put(28, d.MaxValue == null ? 0 : SecondOfDay(d.MaxValue[11..]));
        }
        parts[Field.Bounds] = bounds;
        var flags = c.Flags.ToArray();
        flags[1] = d.AllowCustomValues ? 0 : 1;
        flags[2] = d.AllowMultipleValues ? 1 : 0;
        flags[3] = d.ValueKind is "Discrete" or "DiscreteAndRange" ? 1 : 0;
        flags[4] = d.ValueKind is "Range" or "DiscreteAndRange" ? 1 : 0;
        parts[Field.Flags] = flags.SelectMany(UInt16).ToArray();
        var options = c.Options.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(options, (ushort)(d.ValueKind == "DiscreteAndRange" ? 1 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(options.AsSpan(3), (ushort)(d.DescriptionOnly ? 1 : 0));
        parts[Field.Options] = options;
        var tail = c.Tail.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(tail.AsSpan(2), (ushort)(d.Optional ? 1 : 0));
        parts[Field.Tail] = tail;
        return (parts, head);
    }

    /// <summary>A new definition with SP40's values for every field the dialog does not set.</summary>
    internal static NativeParameterRecord Create(ParameterDefinition definition, int id, string link)
    {
        var (parts, head) = Build(definition, Context.New(id, link));
        return new(parts, head) { Type = definition.Type, Id = id, Link = link, Definition = definition };
    }

    /// <summary>
    /// The definition Crystal adds to a subreport when a link creates its parameter: the name doubles as the prompt text
    /// and the word after it marks the link. A Number or String value is nullable and the unused limits hold the type's
    /// extremes, read from SP40's <c>Pm-customer.customer_id</c> (Number, the Meridian customer statement) and
    /// <c>Pm-?U_Link</c> (String, a report linked in SP40). A Boolean, Date or DateTime value has the form the Crystal
    /// designer stores: not nullable, no limits or bounds, and a Boolean lists false and true. Currency and Time have no example.
    /// </summary>
    internal static NativeParameterRecord CreateLink(string name, string type, int id, string link)
    {
        var (max, min) = type switch
        {
            "Number" => ((double)float.MaxValue, (double)-float.MaxValue),
            "String" => (ParameterDefinition.MaxTextLength, 0d),
            "Boolean" or "Date" or "DateTime" => (0d, 0d),
            _ => throw new ArgumentException("A subreport link parameter takes a Number, String, Boolean, Date or DateTime value.")
        };
        bool nullable = LinkIsNullable(type);
        var definition = new ParameterDefinition { Name = name, Type = type, PromptText = name,
            Values = type == "Boolean" ? [new("false"), new("true")] : [] }.Normalize();
        var context = Context.New(id, link);
        var (parts, head) = Build(definition, context with { Fixed = [0, 1], Flags = [nullable ? 1 : 0, .. context.Flags.Skip(1)] });
        parts[Field.Limits] = [.. UInt16(0), .. Double(max), .. Double(min)];
        // An ordinary Date or DateTime parameter stores a zero day here.
        parts[Field.Bounds] = Enumerable.Repeat((byte)0xff, 32).ToArray();
        return new(parts, head) { Type = type, Id = id, Link = link, Definition = definition, Nullable = nullable };
    }

    internal static bool LinkIsNullable(string type) => type is "Number" or "String";

    /// <summary>
    /// Rewrite the fields whose meaning differs between two definitions. Every other field keeps its stored bytes,
    /// including encodings this writer would not produce.
    /// </summary>
    internal NativeParameterRecord Edit(ParameterDefinition before, ParameterDefinition after)
    {
        var context = Keep();
        var (old, _) = Build(before, context);
        var (fresh, head) = Build(after, context);
        var result = new Dictionary<Field, byte[]>();
        foreach (var field in Fields)
            result[field] = old[field].AsSpan().SequenceEqual(fresh[field]) ? fields[field] : fresh[field];
        return new(result, old[Field.Header].AsSpan().SequenceEqual(fresh[Field.Header]) ? header : head)
            { Type = after.Type, Id = Id, Source = Source, Link = Link, Definition = after, Nullable = Nullable };
    }
}
