using System.Text;
using OpenMcdf;
using RptStudio.Core;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    private const string CustomerPromptId = "crobj://{e63e3967-5cdc-4a21-9d2e-15b7e953d1f7}";

    private static byte[] StringParameterDefinition(byte[] fieldHeader, string name, string prompt, string id, bool multiple, int engineId = 7)
    {
        // Tag 122 joins its prompt by object ID and its current values by engine index.
        byte[] emptyFieldReference = [.. Str(""), 0, .. U16(0xffff)];
        byte[] unsetNumberLimits = [0x47,0xef,0xff,0xff,0xe0,0,0,0, 0xc7,0xef,0xff,0xff,0xe0,0,0,0];
        return Frame(122, [
            .. fieldHeader, .. U16(engineId), .. Str(prompt), .. U16(0), .. emptyFieldReference,
            11, .. U16(0), .. U16(0), .. unsetNumberLimits, .. Str(""),
            .. Enumerable.Repeat((byte)0xff, 32), // Unset date/time limits.
            0, .. U16(0), .. U16(0), .. U16(multiple ? 1 : 0), .. new byte[10],
            .. Str(name), .. U16(0), 0, .. U16(0), 0, .. U16(0),
            0, .. Str(name), .. Str(id), .. U16(0), .. U16(0)]);
    }

    private static byte[] StringRangeCurrentValue(string lower, string upper, string[] points, byte[] xml)
    {
        // Schema 7.2 stores each bound as text, one marker per pair, then the range XML.
        byte[] TextValue(string text)
        {
            var stored = Str(text);
            return [.. I32(stored.Length - 4), .. stored];
        }
        var bounds = new[] { lower, upper }.Concat(points.SelectMany(point => new[] { point, point }));
        int pairCount = 1 + points.Length;
        var record = Frame(49, [.. I32(7), 11, .. U16(1), .. U16(pairCount * 2),
            .. bounds.SelectMany(TextValue), .. U16(pairCount), .. Enumerable.Repeat((byte)3, pairCount), .. U16(0), .. U16(1),
            .. U16(1), .. I32(xml.Length), .. xml]);
        record[3] = 2;
        return record;
    }

    private static void WriteStringPrompt(Storage root, byte[] envelope, string name, string id)
    {
        string xml = $"""
            <CRMetaObjects xmlns="http://www.crystaldecisions.com/report" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><MetaObject><ID>{id}</ID><Object xsi:type="Parameter"><Name>{name}</Name><ValueType>String</ValueType></Object></MetaObject></CRMetaObjects>
            """;
        // PromptManager uses the same compression and cipher as Contents, with a zero IV and no header.
        var zeroIv = envelope[..34];
        zeroIv.AsSpan(16, 16).Fill(0xff);
        var encoded = ContentsCodec.Encode(Encoding.UTF8.GetBytes(xml), zeroIv);
        using var stream = root.TryOpenStream("PromptManager", out var existing) ? existing : root.CreateStream("PromptManager");
        stream.SetLength(0);
        stream.Write(encoded.AsSpan(34));
    }
}
