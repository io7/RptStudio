namespace RptStudio.Core.Legacy85;

// IDs are stream-local MFC object numbers. The host gets counts only. No strings
// or byte ranges from an unrecognized record are sent to a webview.
internal sealed class LegacyModel
{
    internal List<LegacyArea> Areas { get; } = [];
    internal List<LegacySection> Sections { get; } = [];
    internal List<LegacyObject> Objects { get; } = [];
    internal List<LegacyObject> CellObjects { get; } = [];
    internal Dictionary<int, LegacyCrossTab> CrossTabs { get; } = [];
    internal Dictionary<int, LegacyCrossTabCell> CrossTabCells { get; } = [];
    internal Dictionary<int, LegacyCrossTabLevel> CrossTabLevels { get; } = [];
    internal Dictionary<int, LegacyField> Fields { get; } = [];
    internal Dictionary<int, LegacyGroup> Groups { get; } = [];
    internal List<LegacySort> Sorts { get; } = [];
    internal List<LegacyVariable> Variables { get; } = [];
    internal List<LegacyGuide> Guides { get; } = [];
    internal List<LegacyConnection> Connections { get; } = [];
    internal List<LegacyRange> Unmapped { get; } = [];
    internal int[] SelectionFormulas { get; set; } = [];
    internal int[][] FieldPools { get; set; } = [];
    internal int[] Printer { get; set; } = [];
    internal int[] Margins { get; set; } = [];
    internal int[] SectionOrder { get; set; } = [];
    internal int EndOffset { get; set; }
}

internal sealed record LegacyRange(int Owner, int Offset, int Length);
// Cross-tab parts. Byte arrays are stored little-endian values as read.
internal sealed record LegacyCrossTab(int Id, byte[] Settings, int[] Cells, int[] Rows, int[] Columns);
internal sealed record LegacyCrossTabCell(int Id, int Grid, byte[] Box, byte[] Flags, int Content);
internal sealed record LegacyCrossTabLevel(int Id, int Grid, byte[] Area, int[] Cells, int Heading, int Field,
    byte[] Options, string Others, byte[] OtherFlags, string OthersName, int GroupName, byte[] Closing, int TotalLabel);
internal sealed record LegacyGuide(int Id, int Position, int[] Connections);
internal sealed record LegacyConnection(int Id, int Edge, int Guide);
internal sealed record LegacySort(int Field, int Order);
// In Crystal 8.5 RDGroupAreaPair, Order holds the group condition / calendar interval
// (0 = daily/every value, 4 = monthly, etc.), while Direction and SecondaryDirection hold
// the sort order words (0 = Ascending, 1 = Descending, 2 = Original, 3 = Specified).
internal sealed record LegacyGroup(int Index, int Field, int Order, int NameField, int Formula,
    int Direction = 0, int SecondaryDirection = 0);
internal sealed record LegacyVariable(string Name, int Type);
internal sealed record LegacyField(MfcClass Kind, string Name, int Type, int Width, string Alias,
    string? Source = null, int[]? References = null, int Operation = 0, string? DefaultValue = null,
    byte[]? FormulaFlags = null, bool HasUnsupportedDefault = false);

internal sealed record LegacyBandFormat(int Kind, int[] Options, uint Background)
{
    internal bool Suppressed => Options[2] == 0;
    internal bool NewPageBefore => Options[4] != 0;
    internal bool NewPageAfter => Options[5] != 0;
    internal bool KeepTogether => Options[6] != 0;
    internal bool ResetPageNumber => Options[8] != 0;
    internal bool PrintAtBottom => Options[9] != 0;
}

internal sealed record LegacyArea(int Id, int Pair, int Kind, int Group, bool Header,
    LegacyBandFormat Format, int[] Sections);
internal sealed record LegacySection(int Id, int Area, int Kind, int Group, bool Header,
    int Number, int Height, LegacyBandFormat Format, int[] Objects);
internal sealed record LegacyPlacement(int Section, int Left, int Top, int Width, int Height,
    int[] Horizontal, int[] Vertical);
internal sealed record LegacyObjectFormat(bool Suppressed, int Alignment, int VerticalAlignment,
    bool KeepTogether, bool CloseAtPageBreak, bool Grow);
internal sealed record LegacyBorder(int Left, int Right, int Top, int Bottom, bool Tight,
    bool Shadow, uint Background, int Thickness);
internal sealed record LegacyFont(string Face, int Pitch, int Twips, bool Underline, int Weight,
    bool Italic = false, bool Strikeout = false, uint Color = 0);
internal sealed record LegacyNumericFormat(int[] Words, string ThousandsSeparator, string DecimalSeparator,
    string CurrencySymbol, int EnableWord, int[] FormulaHooks);
internal sealed record LegacyDateFormat(int[] Words, string FirstSeparator, string SecondSeparator, string Prefix, string Suffix, int[] FormulaHooks);
internal sealed record LegacyTimeFormat(int[] Words, string AmString, string PmString, string HourMinuteSeparator, string MinuteSecondSeparator, int[] FormulaHooks);
internal sealed record LegacyFieldFormatDetail(bool SuppressIfDuplicated, LegacyNumericFormat Number,
    LegacyNumericFormat Currency, int BooleanOutput, LegacyDateFormat Date, LegacyTimeFormat Time,
    int DateTimeOrder, string DateTimeSeparator);
internal sealed record LegacyFieldFormat(bool SystemDefaults, int Currency, string[] Separators,
    LegacyFieldFormatDetail? Detail = null);
internal sealed record LegacyElement(LegacyFont Font, string? Text, int Field, LegacyFieldFormat? Format);
internal sealed record LegacyParagraph(int Alignment, int Options, LegacyElement[] Elements);
internal sealed record LegacyObject(int Id, int Kind, LegacyPlacement Placement, LegacyObjectFormat Format,
    LegacyBorder Border, int Field, LegacyFont? Font, LegacyFieldFormat? FieldFormat,
    LegacyParagraph[] Paragraphs, string? ChartTitle, int EndSection = 0)
{
    internal LegacyChart? Chart { get; init; }

    // Crystal takes the alignment from the paragraph, even with a zero word on its
    // enclosing text object. Growth also depends on the following option in
    // the observed single-paragraph records. Preserve both stored values.
    internal LegacyObjectFormat DisplayFormat => Kind == 2 && Paragraphs is [var p]
        ? Format with { Alignment = p.Alignment, Grow = Format.Grow && p.Options != 0 }
        : Format;
}
