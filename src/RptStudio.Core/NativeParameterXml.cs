using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

internal static class NativeParameterXml
{
    private static readonly XNamespace ReportNamespace = "http://www.crystaldecisions.com/report";
    private static readonly XNamespace SchemaInstance = "http://www.w3.org/2001/XMLSchema-instance";

    internal static XElement[] Values(TslvRecord record)
    {
        var data = record.Data.AsSpan();
        int at = data.IndexOf("<CRMetaObjects"u8);
        if (at < 4 || BinaryPrimitives.ReadInt32BigEndian(data[(at - 4)..]) != data.Length - at) return [];
        using var bytes = new MemoryStream(record.Data, at, data.Length - at - (data[^1] == 0 ? 1 : 0), writable: false);
        using var reader = XmlReader.Create(bytes, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = data.Length });
        var xml = XDocument.Load(reader);
        return xml.Element(ReportNamespace + "CRMetaObjects")?.Elements(ReportNamespace + "MetaObject")
            .Elements(ReportNamespace + "Object").Where(e => (string?)e.Attribute(SchemaInstance + "type") == "Values")
            .Elements(ReportNamespace + "Value").ToArray() ?? [];
    }

    internal static NativeParameterSelection Read(XElement[] values, NativeParameterPrompt prompt)
    {
        if (values.Length > (prompt.Range ? 128 : 1000) || !prompt.Multiple && values.Length != 1) throw Invalid();
        var result = new List<object?>();
        foreach (var element in values)
        {
            string? kind = (string?)element.Attribute(SchemaInstance + "type");
            if ((string?)element.Element(ReportNamespace + "IsNull") == "true") throw Invalid();
            if (kind == "DiscreteValue" && (prompt.Discrete || prompt.Range) && (string?)element.Element(ReportNamespace + "Value") is string text)
            {
                var point = Parse(text);
                result.Add(prompt.Range ? new { lower = point, upper = point } : point);
            }
            else if (kind == "RangeValue" && prompt.Range)
            {
                var lower = Bound(element, "LBound");
                var upper = Bound(element, "UBound");
                result.Add(new { lower = lower.Value, upper = upper.Value, includeLower = lower.Included, includeUpper = upper.Included });
            }
            else throw Invalid();
        }
        return new(prompt.Range, JsonSerializer.SerializeToElement(prompt.Range || prompt.Multiple ? result : result[0]));

        InvalidDataException Invalid() => new($"The saved values of '{prompt.Name}' could not be read.");
        (object? Value, bool Included) Bound(XElement element, string name)
        {
            string? type = (string?)element.Element(ReportNamespace + (name + "Type"));
            if (type == "Unbounded") return (null, false);
            if (type is not ("Inclusive" or "Exclusive") || (string?)element.Element(ReportNamespace + name) is not string raw) throw Invalid();
            return (Parse(raw), type == "Inclusive");
        }
        object Parse(string text)
        {
            var culture = CultureInfo.InvariantCulture;
            return prompt.NativeType switch
            {
                11 => text,
                6 or 7 when decimal.TryParse(text, NumberStyles.Float, culture, out var n) => n,
                8 when bool.TryParse(text, out var b) => b,
                9 when DateOnly.TryParseExact(text, ["yyyy-MM-dd", "'Date('yyyy','MM','dd')'"], culture,
                    DateTimeStyles.None, out var d) => d.ToString("yyyy-MM-dd", culture),
                10 when TimeOnly.TryParseExact(text, ["HH:mm:ss", "'Time('HH','mm','ss')'"], culture,
                    DateTimeStyles.None, out var t) => t.ToString("HH:mm:ss", culture),
                15 when DateTime.TryParseExact(text, ["yyyy-MM-ddTHH:mm:ss", "'DateTime('yyyy','MM','dd','HH','mm','ss')'"], culture,
                    DateTimeStyles.None, out var dt) => dt.ToString("yyyy-MM-ddTHH:mm:ss", culture),
                _ => throw Invalid()
            };
        }
    }
}
