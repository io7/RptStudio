using System.Buffers.Binary;
using System.Globalization;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

public sealed record FormatTarget(string Scope, int Index = -1, int? Section = null, int? Placement = null, string? Declaration = null, string? Group = null)
{
    public int? TextElement { get; init; }
    public bool IncludeSections { get; init; }
    public bool ChartExpert { get; init; }
    public bool CrossTabExpert { get; init; }
    public bool FormatDialog { get; init; }
}
public sealed record PropertyEdit(string Key, string? Value = null, string? Formula = null, string? Syntax = null)
{
    public bool? DefaultValuesForNulls { get; init; }
    internal bool ChangesFormula => Formula != null || DefaultValuesForNulls.HasValue;

    internal bool Matches(NativeFormula saved, string source, string syntax) =>
        saved.Syntax == syntax && NativeFormula.NormalizeLineBreaks(saved.Text) == NativeFormula.NormalizeLineBreaks(source) &&
        (!DefaultValuesForNulls.HasValue || DefaultValuesForNulls == saved.DefaultValuesForNulls);

    internal bool? NullModeFor(NativeFormula? saved, NativeFormula? destination)
    {
        if (saved == destination) return DefaultValuesForNulls;
        if (saved is { DefaultValuesForNulls: null })
            throw new ArgumentException("The shared formula has an unrecognized null treatment.");
        return DefaultValuesForNulls ?? saved?.DefaultValuesForNulls ?? false;
    }
}
public sealed record SectionPropertyChange(int Section, IReadOnlyList<PropertyEdit> Properties);
public sealed record ObjectFormatChange(FormatTarget Target, IReadOnlyList<PropertyEdit> Properties)
{
    public IReadOnlyList<SectionPropertyChange>? OtherSections { get; init; }
    public bool AllowDiagonalLines { get; init; }
}
public sealed record FormatChoice(string Value, string Label);
public sealed record FormatProperty(string Key, string Tab, string Label, string? Value, string Input,
    IReadOnlyList<FormatChoice>? Choices, string? ResultType, string? Formula, string? Syntax)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Mixed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? UnscaledTwips { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? DefaultValuesForNulls { get; init; }
}
public sealed record SectionFormatPage(int Section, string Name, IReadOnlyList<FormatProperty> Properties);
public sealed record ObjectFormatEditor(string Name, IReadOnlyList<FormatProperty> Properties)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SectionFormatPage>? Sections { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NumberStylePreset>? NumberStyles { get; init; }
}

internal sealed record ObjectLinkFormat(string? ToolTip, string? Target, string Type)
{
    internal bool External => Type is "0" or "1" or "2" or "4" or "5";

    internal string? Address(string? target) =>
        External && Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "ftp" ? target : null;

    internal static ObjectLinkFormat? Read(IEnumerable<TslvRecord> records)
    {
        var record = records.FirstOrDefault(r => r.Tag is 253 or 159 or 161 or 163 or 165 or 167 or 170 or 172 or 175 or 177 or 180 or 182 or 185);
        if (record?.Tag != 253 || FormatProperties.Block.Read(record, 0, 0) is not { } block) return null;
        string? tip = block.Cells.ElementAtOrDefault(12)?.Value;
        string? link = block.Cells.ElementAtOrDefault(7)?.Value;
        string type = block.Cells.ElementAtOrDefault(13)?.Value ?? "6";
        // SAP interprets a retained target or formula on a legacy No Hyperlink record as a file link.
        if (type == "6" && (!string.IsNullOrEmpty(link) || block.Slots.Count > 7 && block.Slots[7] is { Pool: 1, Ordinal: >= 0 })) type = "2";
        return string.IsNullOrEmpty(tip) && type == "6" ? null : new(tip, link, type);
    }
}

internal sealed record PropertySpec(string Key, string Tab, string Label, int Tag, int Field, int Slot = -1,
    string? Hook = null, string Input = "number", string? Options = null, string? Result = null)
{
    internal FormatChoice[]? Choices => Options?.Split('|').Select((option, i) =>
    {
        int split = option.IndexOf('=');
        return split < 0 ? new FormatChoice(i.ToString(CultureInfo.InvariantCulture), option) :
            new FormatChoice(option[..split], option[(split + 1)..]);
    }).ToArray();
}

internal static class FormatProperties
{
    internal static bool IsNumericFormatProperty(string property) => property is
        "Zero" or "Negative" or "Thousands" or "LeadingZero" or
        "DecimalPlaces" or "Rounding" or
        "CurrencySymbolType" or "CurrencyPosition" or "CurrencySymbol" or
        "OneCurrencySymbolPerPage" or
        "ThousandsSymbol" or "DecimalSymbol" or "DisplayReverseSign";

    internal static bool IsTemporalFormatProperty(string property) => property is
        "DateOrder" or "Year" or "Month" or "Day" or "DayOfWeek" or "DateWindowsDefault" or
        "DatePrefix" or "FirstDateSeparator" or "SecondDateSeparator" or "DateSuffix" or
        "DayOfWeekSeparator" or "DayOfWeekPosition" or
        "TimeBase" or "AmPmPosition" or "Hour" or "Minute" or "Second" or
        "AM" or "PM" or "HourSeparator" or "MinuteSeparator" or
        "DateTimeOrder" or "DateTimeSeparator";

    private const string Lines = "None|Single|Double|Dashed|Dotted";
    private const string Horizontal = "Default|Left|Center|Right|Justified";
    internal static readonly PropertySpec[] Specs = [
        new("Suppress", "Common", "Suppress", 253, 0, 0, "Object_Visibility", "inverse", Result:"Boolean"),
        new("Alignment", "Common", "Horizontal alignment", 253, 1, 1, "Horizontal_Alignment", Options:Horizontal, Result:"Number"),
        new("VerticalAlignment", "Common", "Vertical alignment", 253, 2, 2, "Vertical_Alignment", Options:"6=Top|7=Center|8=Bottom", Result:"Number"),
        new("KeepTogether", "Common", "Keep object together", 253, 3, 3, "Keep_Object_Together", "boolean", Result:"Boolean"),
        new("CloseAtPageBreak", "Common", "Close border on page break", 253, 4, 4, "Split_Adornment", "inverse", Result:"Boolean"),
        new("CanGrow", "Common", "Can grow", 253, 5, 5, "Expand", "boolean", Result:"Boolean"),
        new("MaxLines", "Common", "Maximum number of lines (0 for no limit)", 251, 4),
        new("Rotation", "Common", "Text rotation", 253, 8, Options:"0=0°|90=90°|270=270°"),
        new("CssClass", "Common", "CSS class name", 253, 9, Input:"text"),
        new("ToolTip", "Common", "Tool tip text", 253, 12, 6, "Tool_Tip_Text", "text", Result:"String"),
        new("DisplayString", "Common", "Display string", 253, -1, 10, "Display_String", "formula", Result:"String"),
        new("DeltaX", "Common", "X position adjustment (twips)", 253, -1, 11, "DeltaX_Value_Formula", "formula", Result:"Number"),
        new("DeltaWidth", "Common", "Width adjustment (twips)", 253, -1, 12, "DeltaWidth_Value_Formula", "formula", Result:"Number"),
        new("LeftLine", "Border", "Left line", 237, 0, 0, "Left_Line_Style", Options:Lines, Result:"Number"),
        new("RightLine", "Border", "Right line", 237, 1, 1, "Right_Line_Style", Options:Lines, Result:"Number"),
        new("TopLine", "Border", "Top line", 237, 2, 2, "Top_Line_Style", Options:Lines, Result:"Number"),
        new("BottomLine", "Border", "Bottom line", 237, 3, 3, "Bottom_Line_Style", Options:Lines, Result:"Number"),
        new("TightHorizontal", "Border", "Tight horizontal", 237, 4, 4, "Tight_Horizontal", "boolean", Result:"Boolean"),
        new("DropShadow", "Border", "Drop shadow", 237, 6, 6, "Drop_Shadow", "boolean", Result:"Boolean"),
        new("BorderColor", "Border", "Border color", 237, 7, 7, "Fore_Color", "color", Result:"Number"),
        new("BackColor", "Border", "Background color", 237, 8, 8, "Back_Color", "fill", Result:"Number"),
        new("FontName", "Font", "Font", 257, -1, 5, "Font_Name", "font", Result:"String"),
        new("FontStyle", "Font", "Style", 257, -1, 4, "Font_Style", Options:"Regular|Bold|Italic|Bold italic", Result:"Number"),
        new("FontSize", "Font", "Size (points)", 257, -1, 1, "Font_Size", "size", Result:"Number"),
        new("Underline", "Font", "Underline", 257, -1, 3, "Font_Underline", "boolean", Result:"Boolean"),
        new("Strikeout", "Font", "Strikethrough", 257, -1, 2, "Font_Strikeout", "boolean", Result:"Boolean"),
        new("FontColor", "Font", "Font color", 257, 0, 0, "Font_Color", "color", Result:"Number"),
        new("ParagraphAlignment", "Paragraph", "Alignment", 192, 3, Options:Horizontal),
        new("TextLeftIndent", "Paragraph", "Left indent (twips)", 192, 0),
        new("TextRightIndent", "Paragraph", "Right indent (twips)", 192, 1),
        new("TextFirstIndent", "Paragraph", "First line indent (twips)", 192, 2),
        new("FirstIndent", "Paragraph", "First line indent (twips)", 251, 1),
        new("LeftIndent", "Paragraph", "Left indent (twips)", 251, 2),
        new("RightIndent", "Paragraph", "Right indent (twips)", 251, 3),
        new("Interpretation", "Paragraph", "Text interpretation", 251, 5, Options:"None|RTF text|HTML text"),
        new("SuppressDuplicate", "Common", "Suppress if duplicated", 241, 0, 0, "Suppress_If_Duplicate", "boolean", Result:"Boolean"),
        new("SystemDefaults", "Field", "Use system defaults", 241, 1, Input:"boolean"),
        new("Zero", "Number", "Suppress if zero", 249, 0, 0, "Suppress_If_Zero", "boolean", Result:"Boolean"),
        new("Negative", "Number", "Negative numbers", 249, 1, 1, "Negative_Type", Options:"Unsigned|Leading minus|Trailing minus|Parentheses", Result:"Number"),
        new("Thousands", "Number", "Thousands separator", 249, 2, 2, "Use_Thousands_Separators", "boolean", Result:"Boolean"),
        new("LeadingZero", "Number", "Leading zero", 249, 3, 3, "Use_Leading_Zero", "boolean", Result:"Boolean"),
        new("DecimalPlaces", "Number", "Decimals", 249, 4, 4, "N_Decimal_Places", Options:"0|1|2|3|4|5|6|7|8|9|10", Result:"Number"),
        new("Rounding", "Number", "Rounding", 249, 5, 5, "Rounding_Type", Options:"1=0.0000000001|2=0.000000001|3=0.00000001|4=0.0000001|5=0.000001|6=0.00001|7=0.0001|8=0.001|9=0.01|10=0.1|11=1|12=10|13=100|14=1000|15=10000|16=100000|17=1000000", Result:"Number"),
        new("ThousandsSymbol", "Number", "Thousands symbol", 249, 9, 9, "Thousand_Symbol", "text", Result:"String"),
        new("DecimalSymbol", "Number", "Decimal symbol", 249, 10, 10, "Decimal_Symbol", "text", Result:"String"),
        new("CurrencySymbolType", "Number", "Currency symbol type", 249, 6, 6, "Currency_Symbol_Type", Options:"0=No currency symbol|1=Fixed currency symbol|2=Floating currency symbol", Result:"Number"),
        new("OneCurrencySymbolPerPage", "Number", "One symbol per page", 249, 7, 7, "Use_One_Currency_Symbol_Per_Page", "boolean", Result:"Boolean"),
        new("CurrencyPosition", "Number", "Currency symbol position", 249, 8, 8, "Currency_Position_Type", Options:"0=$-123 / $(123)|1=-$123 / ($123)|2=-123$ / (123)$|3=-123$ / (123$)", Result:"Number"),
        new("CurrencySymbol", "Number", "Currency symbol", 249, 11, 11, "Currency_Symbol", Input:"text", Result:"String"),
        new("DisplayReverseSign", "Number", "Reverse sign for display", 249, 14, 13, "Use_Reverse_Sign_For_Display", "boolean", Result:"Boolean"),
        new("ZeroValueString", "Number", "Show zero values as", 249, 15, Input:"text"),
        new("BooleanOutput", "Boolean", "Display", 239, 0, 0, "Boolean_Output_Type", Options:"True / False|T / F|Yes / No|Y / N|1 / 0", Result:"Number"),
        new("DateOrder", "Date", "Date order", 243, 0, 0, "Date_Order", Options:"Year, month, day|Day, month, year|Month, day, year", Result:"Number"),
        new("Year", "Date", "Year", 243, 1, 1, "Year_Type", Options:"Two digits|Four digits|None", Result:"Number"),
        new("Month", "Date", "Month", 243, 2, 2, "Month_Type", Options:"Numeric|Leading zero|Short name|Full name|None", Result:"Number"),
        new("Day", "Date", "Day", 243, 3, 3, "Day_Type", Options:"Numeric|Leading zero|None", Result:"Number"),
        new("DayOfWeek", "Date", "Day of week", 243, 4, 4, "Day_Of_Week_Type", Options:"Short name|Full name|None", Result:"Number"),
        new("DateWindowsDefault", "Date", "Windows default", 243, 5, 5, "Date_Windows_Default_Type", Options:"Windows default long|Windows default short|Custom", Result:"Number"),
        new("DatePrefix", "Date", "Prefix", 243, 8, 8, "Date_Zero_Separator", Input:"text", Result:"String"),
        new("FirstDateSeparator", "Date", "First separator", 243, 9, 9, "Date_First_Separator", Input:"text", Result:"String"),
        new("SecondDateSeparator", "Date", "Second separator", 243, 10, 10, "Date_Second_Separator", Input:"text", Result:"String"),
        new("DateSuffix", "Date", "Suffix", 243, 11, 11, "Date_Third_Separator", Input:"text", Result:"String"),
        new("DayOfWeekSeparator", "Date", "Day of week separator", 243, 12, 12, "Day_Of_Week_Separator", Input:"text", Result:"String"),
        new("DayOfWeekPosition", "Date", "Day of week position", 243, 13, 13, "Day_Of_Week_Position", Options:"Leading|Trailing", Result:"Number"),
        new("TimeBase", "Time", "Clock", 247, 0, 0, "Time_Base", Options:"12 hour|24 hour", Result:"Number"),
        new("AmPmPosition", "Time", "AM/PM position", 247, 1, 1, "AM_PM_Type", Options:"Before|After", Result:"Number"),
        new("Hour", "Time", "Hour", 247, 2, 2, "Hour_Type", Options:"Leading zero|Numeric|None", Result:"Number"),
        new("Minute", "Time", "Minute", 247, 3, 3, "Minute_Type", Options:"Leading zero|Numeric|None", Result:"Number"),
        new("Second", "Time", "Second", 247, 4, 4, "Second_Type", Options:"Leading zero|Numeric|None", Result:"Number"),
        new("AM", "Time", "AM text", 247, 5, 7, "AM_String", Input:"text", Result:"String"),
        new("PM", "Time", "PM text", 247, 6, 8, "PM_String", Input:"text", Result:"String"),
        new("HourSeparator", "Time", "Hour separator", 247, 7, 5, "Hour_Minute_Separator", Input:"text", Result:"String"),
        new("MinuteSeparator", "Time", "Minute separator", 247, 8, 6, "Minute_Second_Separator", Input:"text", Result:"String"),
        new("DateTimeOrder", "Date and time", "Order", 245, 0, 0, "Date_Time_Order", Options:"Date then time|Time then date|Date only|Time only", Result:"Number"),
        new("DateTimeSeparator", "Date and time", "Separator", 245, 1, 1, "Date_Time_Separator_String", Input:"text", Result:"String"),
        new("HyperlinkType", "Hyperlink", "Link type", 253, 13, Options:"6=No Hyperlink|0=A Website on the Internet|4=Current Website Field Value|1=An E-mail Address|2=A File|5=Current E-mail Field Value|7=Report Part Drilldown|8=Another Report Object"),
        new("Hyperlink", "Hyperlink", "Link target", 253, 7, 7, "Hyperlink_Text", "text", Result:"String")
    ];

    // Each letter describes one stored field. Optional trailing values end at the record boundary.
    // e: native ordinal, w: 16-bit integer, i: 32-bit integer, s: modified UTF-8, c: COLORREF.
    private static string Schema(int tag) => tag switch
    {
        255 => "ewwwwwwwwwwwc",
        253 => "weewwwsswswwse",
        237 => "eeeewwwcci",
        257 => "c",
        192 => "iiiewweie",
        241 => "ww",
        249 => "wewwweewessswwws",
        239 => "e",
        251 => "eiiiweeiie",
        243 => "eeeeeeeesssssee",
        247 => "eeeeessss",
        245 => "es",
        _ => ""
    };

    internal static byte[] HookBytes(string name, int ordinal) => name.Length == 0
        ? [0, 0, 0, 1, 0, 0, 255, 255] : [..FormulaString.Native("@" + name), 1, ..UInt16(ordinal)];

    internal sealed record Cell(int Start, int End, char Type, string Value);
    internal sealed class Block
    {
        public required TslvRecord Record { get; init; }
        public required byte[] Data { get; init; }
        public required int Prefix { get; init; }
        public List<Cell> Cells { get; } = [];
        public List<(int Start, int End, string Name, int Ordinal, byte Pool)> Slots { get; } = [];

        internal required int Offset { get; init; }
        internal required int StoredLength { get; init; }

        internal static Block? Read(ReportDefinitionPart part, TslvRecord record) =>
            record.Schema == 0x700 && part.Payload[record.StreamOffset] == (0xf8 | (record.Tag >> 8))
                ? Read(record, record.StreamOffset, 8 + record.Data.Length) : null;

        internal static Block? Read(TslvRecord record, int offset, int storedLength)
        {
            int tag = record.Tag;
            int prefix = 0;
            byte[] data = record.Data;
            if (tag != 192)
            {
                var inner = record.ParseChildren().FirstOrDefault();
                if (inner == null || inner.Tag != tag - 1 || record.Data[0] != (0xf8 | (inner.Tag >> 8)) || inner.Schema != 0x700) return null;
                data = inner.Data;
                prefix = 8 + data.Length;
            }
            var block = new Block { Record = record, Data = data, Prefix = prefix, Offset = offset, StoredLength = storedLength };
            var leaf = new TslvRecord { Tag = tag - 1, Data = data };
            int p = 0;
            foreach (char type in Schema(tag))
            {
                int a = p;
                if (p >= data.Length) break;
                string? value;
                if (type == 'e')
                {
                    int ordinal = leaf.ReadOrdinal(ref p);
                    if (ordinal < 0) break;
                    value = ordinal.ToString(CultureInfo.InvariantCulture);
                }
                else if (type == 's')
                {
                    value = leaf.ReadMutf8String(p, out int used);
                    if (value == null || used < 5 || used > data.Length - p) break;
                    p += used;
                }
                else
                {
                    int count = type == 'w' ? 2 : 4;
                    if (count > data.Length - p) break;
                    value = type switch
                    {
                        'w' => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p)).ToString(CultureInfo.InvariantCulture),
                        'c' => data.AsSpan(p, 4).SequenceEqual((ReadOnlySpan<byte>)[255, 255, 255, 255]) ? "" : $"#{data[p + 3]:X2}{data[p + 2]:X2}{data[p + 1]:X2}",
                        _ => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p)).ToString(CultureInfo.InvariantCulture)
                    };
                    p += count;
                }
                block.Cells.Add(new(a, p, type, value));
            }
            if (prefix == 0) return block;
            for (int a = prefix; a < record.Data.Length;)
            {
                string? name = record.ReadMutf8String(a, out int used);
                if (name == null || used < 5 || used > record.Data.Length - a - 3) break;
                int trailer = a + used;
                block.Slots.Add((a, trailer + 3, name.TrimStart('@'), BinaryPrimitives.ReadInt16BigEndian(record.Data.AsSpan(trailer + 1)), record.Data[trailer]));
                a = trailer + 3;
            }
            return block;
        }

        internal byte[] SetValue(Cell cell, string value)
        {
            byte[] encoded;
            if (cell.Type == 's')
            {
                if (!FormulaString.Supported(value) || value.Length > 4096) throw new ArgumentException("Enter text of up to 4,096 characters.");
                encoded = FormulaString.Native(value);
            }
            else if (cell.Type == 'c')
            {
                if (value.Length == 0) encoded = [255, 255, 255, 255];
                else
                {
                    if (value.Length != 7 || value[0] != '#' || value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0)
                        throw new ArgumentException("Use a color in #RRGGBB format.");
                    var rgb = Convert.FromHexString(value.AsSpan(1));
                    encoded = [0, rgb[2], rgb[1], rgb[0]];
                }
            }
            else
            {
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ||
                    cell.Type == 'w' && (uint)number > ushort.MaxValue || cell.Type == 'e' && (uint)number >= 128)
                    throw new ArgumentException("Enter a value within the native property's range.");
                encoded = cell.Type switch { 'w' => UInt16(number), 'e' => [(byte)number], _ => Int32(number) };
            }
            byte[] changed = [.. Data.AsSpan(0, cell.Start), .. encoded, .. Data.AsSpan(cell.End)];
            return Prefix == 0 ? Frame(Record.Tag, changed) :
                Frame(Record.Tag, [.. Frame(Record.Tag - 1, changed), .. Record.Data.AsSpan(Prefix)]);
        }

        internal byte[] SetHook(int slot, string name, int ordinal)
        {
            var s = Slots[slot];
            byte[] link = HookBytes(name, ordinal);
            return Frame(Record.Tag, [.. Record.Data.AsSpan(0, s.Start), .. link, .. Record.Data.AsSpan(s.End)]);
        }

        internal byte[]? WithoutConditions()
        {
            if (!Slots.Any(slot => slot.Name.Length != 0 || slot.Ordinal >= 0)) return null;
            using var data = new MemoryStream();
            byte[] empty = HookBytes("", -1);
            int start = 0;
            foreach (var slot in Slots)
            {
                if (slot.Name.Length == 0 && slot.Ordinal < 0) continue;
                data.Write(Record.Data.AsSpan(start, slot.Start - start));
                data.Write(empty);
                start = slot.End;
            }
            data.Write(Record.Data.AsSpan(start));
            return Frame(Record.Tag, data.ToArray());
        }
    }
}
