using System.Globalization;
using System.Text.Json.Serialization;
using static RptStudio.Core.FormatProperties;

namespace RptStudio.Core;

/// <summary>The frame of a picture. An edge without a line is null. A color alone draws nothing, but a formula can add the lines.</summary>
public sealed record PictureFrame(string? Left, string? Right, string? Top, string? Bottom, string Color, string? Fill, bool Shadow)
{
    [JsonIgnore]
    internal bool Draws => (Left ?? Right ?? Top ?? Bottom ?? Fill) != null || Shadow;
}

/// <summary>
/// Stored Format Editor settings that turn, place or frame an object. The report model has no
/// place for them, so the print and both canvases read them here. Null for an object that keeps
/// every default.
/// </summary>
public sealed record ObjectLook
{
    /// <summary>Degrees counter-clockwise: 90 reads upwards, 270 reads downwards.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Rotation { get; init; }
    /// <summary>"Middle" or "Bottom"; null at the top.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VerticalAlignment { get; init; }
    /// <summary>A field's paragraph indents in twips. The first line is measured from the left indent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FirstIndent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LeftIndent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RightIndent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PictureFrame? Frame { get; init; }

    /// <summary>False for a picture frame that has a color and nothing to color.</summary>
    [JsonIgnore]
    internal bool Prints => Frame?.Draws ?? true;

    [JsonIgnore]
    internal bool Indented => FirstIndent != 0 || LeftIndent != 0 || RightIndent != 0;

    internal static bool IsPicture(string kind) => kind is "Picture" or "OLE object" or "BLOB field";

    // A cross-tab cell is laid out by its grid, which has no place for paragraph indents.
    private static ObjectLook? ReadCell(ReportDefinitionPart part, ControlRecord control)
    {
        if (control.FormatRecords(part.Records).Where(r => r.Tag == 253).Take(2).ToArray() is not [var record] ||
            Block.Read(part, record) is not { } format) return null;
        var look = Placement(format);
        return look == new ObjectLook() ? null : look;
    }

    private static ObjectLook Placement(Block? format) => new()
    {
        Rotation = format?.Cells.ElementAtOrDefault(8)?.Value switch { "90" => 90, "270" => 270, _ => 0 },
        VerticalAlignment = format?.Cells.ElementAtOrDefault(2)?.Value switch { "7" => "Middle", "8" => "Bottom", _ => null }
    };

    internal static ObjectLook? Read(ReportDefinitionPart part, ControlRecord? control)
    {
        if (control == null) return null;
        if (control.GridId != null) return ReadCell(part, control);
        bool text = control.Kind is "Text" or "Field" or "Field heading", picture = IsPicture(control.Kind);
        if (!text && !picture) return null;
        var records = control.FormatRecords(part.Records).Where(r => r.Tag == (picture ? 237 : 253) || r.Tag == 251 && control.Kind == "Field").ToLookup(r => r.Tag);
        Block? Single(int tag) => records[tag].Take(2).ToArray() is [var record] ? Block.Read(part, record) : null;
        ObjectLook look;
        if (picture)
        {
            if (Single(237) is not { } border) return null;
            string? Edge(int field) => border.Cells.ElementAtOrDefault(field)?.Value switch
            {
                "1" => "Solid", "2" => "Double", "3" => "Dashed", "4" => "Dotted", _ => null
            };
            string? Color(int field) => border.Cells.ElementAtOrDefault(field)?.Value is { Length: > 0 } color ? color : null;
            var frame = new PictureFrame(Edge(0), Edge(1), Edge(2), Edge(3), Color(7) ?? "#000000", Color(8),
                border.Cells.ElementAtOrDefault(6)?.Value is { } shadow && shadow != "0");
            if (!frame.Draws && frame.Color == "#000000") return null;
            look = new() { Frame = frame };
        }
        else
        {
            // Only a string field has paragraph settings.
            var paragraph = records[251].Any() && part.FieldType(control) == 11 ? Single(251) : null;
            int Indent(int field) => int.TryParse(paragraph?.Cells.ElementAtOrDefault(field)?.Value, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out int twips) ? twips : 0;
            look = Placement(Single(253)) with { FirstIndent = Indent(1), LeftIndent = Indent(2), RightIndent = Indent(3) };
        }
        return look == new ObjectLook() ? null : look;
    }
}
