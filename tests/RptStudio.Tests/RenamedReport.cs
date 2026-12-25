using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenMcdf;
using RptStudio.Core;

namespace RptStudio.Tests;

// A stored report and its data with another letter in the name of each column and formula: "amount" is "ømount".
// A rule of the caller's gives other names, also to the tables.
internal sealed class RenamedReport
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);
    private static readonly Regex Summary = new(@"\A(Percentage of )?(Sum|Count|Distinct ?Count|Avg|Average|Max|Maximum|Min|Minimum|StdDev|Variance) of ", RegexOptions.CultureInvariant);
    private readonly Dictionary<string, string> columns = new(StringComparer.OrdinalIgnoreCase), formulas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string>? rule;

    internal byte[] File { get; }
    internal int Names => columns.Count + formulas.Count;

    internal RenamedReport(byte[] file, Func<string, string>? rule = null)
    {
        this.rule = rule;
        Collect(ReportDocument.Open(file).Layout);
        using var output = new MemoryStream();
        output.Write(file);
        output.Position = 0;
        using (var root = RootStorage.Open(output, StorageModeFlags.LeaveOpen)) Rename(root);
        File = output.ToArray();
    }

    internal JsonElement Data(string json) => JsonSerializer.SerializeToElement(Data(JsonNode.Parse(json)));

    private JsonNode? Data(JsonNode? node) => node switch
    {
        JsonObject item => new JsonObject(item.Select(p => KeyValuePair.Create(columns.GetValueOrDefault(p.Key) ?? tables.GetValueOrDefault(p.Key) ?? Reference(p.Key), Data(p.Value)))),
        JsonArray list => new JsonArray(list.Select(Data).ToArray()),
        _ => node?.DeepClone()
    };

    private void Collect(ReportLayout layout)
    {
        // The list of fields leaves out the columns that hold pictures.
        var pictures = layout.Sections.SelectMany(s => s.Objects).Where(o => o.DatabasePictureIndex != null).Select(o => o.Binding).OfType<string>().Where(b => b.Contains('.'));
        foreach (string source in layout.DatabaseFields.Concat(pictures))
        {
            int dot = source.IndexOf('.');
            tables.TryAdd(source[..dot], rule?.Invoke(source[..dot]) ?? source[..dot]);
            columns.TryAdd(source[(dot + 1)..], (rule ?? Change)(source[(dot + 1)..]));
        }
        foreach (string name in layout.Formulas.Keys.Where(n => n is not ("Record_Selection" or "Group_Selection" or "Saved Data Selection") && !n.StartsWith("Group #", StringComparison.Ordinal)))
            formulas.TryAdd(name, (rule ?? Change)(name));
        foreach (var child in layout.Subreports) Collect(child.Layout);
    }

    private static string Change(string name)
    {
        int i = name.IndexOfAny([.. "aeiouAEIOU"]);
        return i < 0 ? name + "ø" : name[..i] + "ø" + name[(i + 1)..];
    }

    private string Reference(string text)
    {
        if (Summary.Match(text) is { Success: true } summary) return summary.Value + Reference(text[summary.Length..]);
        if (text.StartsWith('@')) return formulas.TryGetValue(text[1..], out var formula) ? "@" + formula : text;
        int dot = text.IndexOf('.');
        return dot > 0 && tables.TryGetValue(text[..dot], out var table) && columns.TryGetValue(text[(dot + 1)..], out var column) ? table + "." + column : text;
    }

    // The texts that name a field: a formula, a name alone, "Table.Column" and the captions of a chart, "Table Column".
    private string Text(string text)
    {
        if (text.Contains('{')) return Regex.Replace(text, @"\{([^{}]+)\}", m => "{" + Reference(m.Groups[1].Value.Trim()) + "}");
        if (columns.TryGetValue(text, out var name) || formulas.TryGetValue(text, out name) || tables.TryGetValue(text, out name)) return name;
        foreach (var (table, next) in tables)
            if (text.StartsWith(table + " ", StringComparison.OrdinalIgnoreCase) && columns.TryGetValue(text[(table.Length + 1)..], out name)) return next + " " + name;
        return Reference(text);
    }

    private void Rename(Storage storage)
    {
        Replace("Contents", bytes => ContentsCodec.Encode(Rename(ContentsCodec.Decode(bytes)), bytes));
        Replace("QESession", bytes =>
        {
            int budget = ContentsCodec.MaxPayloadSize;
            return ContentsCodec.EncodeQuerySession(Rename(ContentsCodec.DecodeQuerySession(bytes, ref budget)), bytes);
        });
        foreach (var entry in storage.EnumerateEntries().Where(e => e.Type == EntryType.Storage && e.Name.StartsWith("Subdocument ", StringComparison.Ordinal)).ToArray())
            Rename(storage.OpenStorage(entry.Name));

        void Replace(string name, Func<byte[], byte[]> change)
        {
            if (!storage.TryOpenStream(name, out var stream)) return;
            using (stream)
            {
                byte[] bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                byte[] next = change(bytes);
                stream.SetLength(next.Length);
                stream.Position = 0;
                stream.Write(next);
            }
        }
    }

    // Both streams are records in records, each masked with its own tag, with texts of a length and a final zero.
    private byte[] Rename(byte[] data)
    {
        using var result = new MemoryStream();
        for (int at = 0; at < data.Length;)
        {
            int head = data[at] is >= 0xF8 and <= 0xFB ? 4 : data[at] == 0xD8 ? 2 : 0;
            int size = head == 0 || at + head + 4 > data.Length ? -1 : BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at + head));
            if (size >= 0 && size <= data.Length - at - head - 4)
            {
                byte tag = data[at + 1];
                byte[] body = data[(at + head + 4)..(at + head + 4 + size)];
                for (int i = 0; i < size; i++) body[i] ^= tag;
                // The header of an object holds the object's own name.
                if (tag != 158) body = Rename(body);
                for (int i = 0; i < body.Length; i++) body[i] ^= tag;
                result.Write(data, at, head);
                Write(body);
                at += head + 4 + size;
            }
            else if (at + 6 <= data.Length && BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at)) is >= 2 and var n && n <= data.Length - at - 4 && data[at + 3 + n] == 0 &&
                Read(data.AsSpan(at + 4, n - 1)) is { } text)
            {
                Write([.. Encoding.UTF8.GetBytes(Text(text)), 0]);
                at += 4 + n;
            }
            else result.WriteByte(data[at++]);
        }
        return result.ToArray();

        void Write(byte[] bytes)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
            result.Write(size);
            result.Write(bytes);
        }

        static string? Read(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Contains((byte)0)) return null;
            try { return Utf8.GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
        }
    }
}
