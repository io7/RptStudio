using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Parser.OleStorage;

namespace RptStudio.Core;

internal sealed record NativeParameterSelection(bool Ranges, JsonElement Values)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Dictionary<string, JsonElement> ReadForRow(byte[] template, IReadOnlyDictionary<string, NativeParameterPrompt> prompts)
    {
        var selected = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var byId = prompts.Values.Where(p => p.CanReadSaved).GroupBy(p => p.Id)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
        if (byId.Count == 0) return selected;
        using var ole = OleReader.Open(new MemoryStream(template, writable: false));
        int budget = ContentsCodec.MaxPayloadSize;
        foreach (string stream in ole.ListStreamNames().Where(n => n.StartsWith("ReportParametersStream ", StringComparison.Ordinal)))
        {
            var payload = ContentsCodec.Decode(ole.ReadStream(stream), ref budget);
            foreach (var record in TslvReader.ReadAll(payload).Where(r => r.Tag == 49 && r.Data.Length >= 4))
                if (byId.TryGetValue(record.ReadInt32BE(0), out var prompt) && Read(record, prompt) is { } current)
                    selected["?" + prompt.Name] = current.Values;
        }
        return selected;
    }

    // SP40's tag 49 can store the selected values directly, without a Values XML document.
    internal static NativeParameterSelection? Read(TslvRecord record, NativeParameterPrompt prompt, XElement[]? xmlValues = null)
    {
        if (record.Data.Length < 4 || record.ReadInt32BE(0) != prompt.Id) return null;
        var valuesXml = xmlValues ?? NativeParameterXml.Values(record);
        if (valuesXml.Length > 0) return NativeParameterXml.Read(valuesXml, prompt);
        var data = record.Data;
        if (record.Schema != 0x702 || data.Length < 17 || data[4] != prompt.NativeType) return null;
        int mode = record.ReadInt16BE(5), count = record.ReadInt16BE(7);
        if (mode is not (0 or 1) || count > (mode == 0 ? 1000 : 256)) throw Invalid();
        var values = new object?[count];
        int at = 9;
        for (int i = 0; i < count; i++)
        {
            if (data.Length - at < 4) throw Invalid();
            int width = record.ReadInt32BE(at);
            at += 4;
            if (width < 0 || width > data.Length - at) throw Invalid();
            var span = data.AsSpan(at, width);
            if (width == 0) continue;
            if (prompt.NativeType == 11)
            {
                // SP40 writes the UTF-16 length and then the UTF-8 byte length, each including its terminator.
                if (data.Length - at < 4) throw Invalid();
                int bytes = record.ReadInt32BE(at);
                at += 4;
                if (bytes <= 0 || bytes > data.Length - at || data[at + bytes - 1] != 0) throw Invalid();
                string text;
                try { text = Utf8.GetString(data, at, bytes - 1); }
                catch (DecoderFallbackException) { throw Invalid(); }
                if (text.Length != width - 1) throw Invalid();
                values[i] = text;
                at += bytes;
                continue;
            }
            values[i] = prompt.NativeType switch
            {
                6 or 7 when width == 8 => Number(span),
                8 when width == 2 => BinaryPrimitives.ReadInt16BigEndian(span) != 0,
                9 when width == 4 => Day(span),
                10 when width == 4 => Time(span),
                15 when width == 8 => Day(span) + "T" + Time(span[4..]),
                _ => throw Invalid()
            };
            at += width;
        }
        if (data.Length - at < 8 || mode == 0 && (record.ReadInt16BE(at) != 0 || !prompt.Discrete)) throw Invalid();
        if (mode == 0)
        {
            if (count == 0 && !prompt.Optional || count > 1 && !prompt.Multiple) throw Invalid();
            return new(false, JsonSerializer.SerializeToElement(count == 0 ? null : prompt.Multiple ? values : values[0]));
        }
        int pairs = record.ReadInt16BE(at);
        if (!prompt.Range || pairs == 0 || count != pairs * 2 || data.Length - at - 2 < pairs) throw Invalid();
        var intervals = new List<JsonElement>(pairs);
        for (int i = 0; i < pairs; i++)
        {
            int flags = data[at + 2 + i];
            if ((flags & ~0x8f) != 0) throw Invalid();
            var json = JsonSerializer.SerializeToElement(new { lower = (flags & 8) != 0 ? null : values[i * 2],
                upper = (flags & 4) != 0 ? null : values[i * 2 + 1], includeLower = (flags & 2) != 0, includeUpper = (flags & 1) != 0 });
            intervals.Add(json);
        }
        return new(true, JsonSerializer.SerializeToElement(intervals));

        InvalidDataException Invalid() => new($"The saved values of '{prompt.Name}' could not be read.");
        decimal Number(ReadOnlySpan<byte> bytes)
        {
            try { return (decimal)(BinaryPrimitives.ReadDoubleBigEndian(bytes) / 100d); }
            catch (OverflowException) { throw Invalid(); }
        }
        string Day(ReadOnlySpan<byte> bytes)
        {
            long day = (long)BinaryPrimitives.ReadInt32BigEndian(bytes) - 1_721_425;
            if (day < 0 || day > DateOnly.MaxValue.DayNumber) throw Invalid();
            return DateOnly.FromDayNumber((int)day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        static string Time(ReadOnlySpan<byte> bytes)
        {
            int seconds = BinaryPrimitives.ReadInt32BigEndian(bytes);
            if (seconds is < 0 or >= 86_400) throw new InvalidDataException("A saved parameter time is outside the report day.");
            return TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(seconds)).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }
    }
}
