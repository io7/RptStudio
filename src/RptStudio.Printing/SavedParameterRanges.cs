using System.Buffers.Binary;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Parser.OleStorage;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class SavedParameterRanges
{
    private static readonly XNamespace SchemaInstance = "http://www.w3.org/2001/XMLSchema-instance";

    // A parameter's saved current values are independent of the pick list in its
    // definition. The two streams identify the parameter by its engine index.
    internal static Dictionary<string, List<ParameterInterval>> Read(byte[] template, ReportDefinition report,
        IReadOnlyDictionary<string, NativeParameterPrompt>? prompts = null, IDictionary<string, object?>? selections = null)
    {
        var result = new Dictionary<string, List<ParameterInterval>>(StringComparer.OrdinalIgnoreCase);
        var fields = report.Fields.OfType<ParameterField>().ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        if (fields.Count == 0) return result;
        using var ole = OleReader.Open(new MemoryStream(template, writable: false));
        var streams = ole.ListStreamNames().Where(n => n.StartsWith("ReportParametersStream ", StringComparison.Ordinal)).ToArray();
        if (streams.Length == 0) return result;
        var records = TslvReader.ReadAll(ContentsCodec.Decode(ole.ReadStream("Contents")));
        var names = new Dictionary<int, string>();
        foreach (var record in records.Where(r => r.Tag == 122))
        {
            // The tag-113 field header is followed by the big-endian parameter index.
            var bytes = record.Data.AsSpan();
            if (bytes.Length < 10 || bytes[0] != 0xf8 || bytes[1] != 113) continue;
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]);
            if (length < 4 || length > bytes.Length - 10) continue;
            string? name = record.ParseChildren().FirstOrDefault()?.ReadMutf8String(0, out _);
            if (name == null || !fields.ContainsKey(name)) continue;
            int index = BinaryPrimitives.ReadUInt16BigEndian(bytes[(8 + length)..]);
            if (!names.TryAdd(index, name) && !names[index].Equals(name, StringComparison.OrdinalIgnoreCase))
                names[index] = ""; // An ambiguous index must never borrow a different parameter's last value.
        }
        var saved = new Dictionary<string, List<XElement>>(StringComparer.OrdinalIgnoreCase);
        int budget = ContentsCodec.MaxPayloadSize;
        foreach (string stream in streams)
        {
            var payload = ContentsCodec.Decode(ole.ReadStream(stream), ref budget);
            foreach (var record in TslvReader.ReadAll(payload).Where(r => r.Tag == 49 && r.Data.Length >= 4))
            {
                if (!names.TryGetValue(record.ReadInt32BE(0), out var name) || name.Length == 0) continue;
                var prompt = prompts?.GetValueOrDefault(name);
                if (prompt is { CanReadSaved: false }) continue;
                var current = NativeParameterXml.Values(record);
                if (prompt != null && selections != null && NativeParameterSelection.Read(record, prompt, current) is { } selected)
                {
                    if (selected.Ranges)
                        result[name] = selected.Values.EnumerateArray().Select(item => ParameterInterval.FromJson(fields[name], item, report.CaseInsensitiveStrings)).ToList();
                    else selections[name] = selected.Values.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.Null => null,
                        System.Text.Json.JsonValueKind.Number => selected.Values.GetDecimal(),
                        System.Text.Json.JsonValueKind.String => selected.Values.GetString(),
                        System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => selected.Values.GetBoolean(),
                        _ => prompt.BindArray(selected.Values)
                    };
                    continue;
                }
                if (!saved.TryGetValue(name, out var values)) saved.Add(name, values = []);
                values.AddRange(current);
            }
        }
        foreach (var (name, values) in saved)
        {
            if (!values.Any(v => (string?)v.Attribute(SchemaInstance + "type") == "RangeValue")) continue;
            var intervals = new List<ParameterInterval>();
            foreach (var value in values)
            {
                string? kind = (string?)value.Attribute(SchemaInstance + "type");
                if ((string?)value.Element(value.Name.Namespace + "IsNull") == "true")
                    throw new InvalidDataException($"The saved range of '{name}' contains a null.");
                if (kind == "RangeValue") intervals.Add(ParameterInterval.FromNative(fields[name], value, report.CaseInsensitiveStrings));
                else if (kind == "DiscreteValue" && (string?)value.Element(value.Name.Namespace + "Value") is string discrete)
                    intervals.Add(ParameterInterval.NativePoint(fields[name], discrete));
                else throw new InvalidDataException($"The saved range of '{name}' contains an unreadable value.");
            }
            result.Add(name, intervals);
        }
        return result;
    }
}
