using System.Text.Json.Serialization;

namespace RptStudio.Core;

public sealed record FormulaComponent(string Name, string Insert);
public sealed record FormulaComponentGroup(string Pane, string Name, IReadOnlyList<FormulaComponent> Items)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Syntax { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReportOnly { get; init; }
}

internal static class FormulaComponents
{
    private static FormulaComponentGroup Functions(string category, string names, string? syntax = null, bool reportOnly = false) =>
        new("Functions", category, names.Split(' ').Select(name => new FormulaComponent(name, name + "()")).ToArray())
        { Syntax = syntax, ReportOnly = reportOnly };

    private static FormulaComponentGroup Words(string pane, string category, string names, bool reportOnly = false) =>
        new(pane, category, names.Split(' ').Select(name => new FormulaComponent(name, name)).ToArray()) { ReportOnly = reportOnly };

    private static FormulaComponentGroup Operators(string category, string tokens, string? syntax = null) =>
        new("Operators", category, tokens.Split(' ').Select(op => new FormulaComponent(op, " " + op + " ")).ToArray()) { Syntax = syntax };

    internal static readonly FormulaComponentGroup[] Vocabulary =
    [
        Functions("Strings", "Asc Chr Filter InStr InStrRev Join Left Len LowerCase LTrim Mid ProperCase Replace ReplicateString Right RTrim Space Split StrCmp StrReverse Trim UpperCase"),
        Functions("Numbers", "Abs Atn Ceiling Cos Exp Fix Floor Int Log MRound Remainder Round RoundUp Sgn Sin Sqr Tan Truncate"),
        Functions("Conversion", "CBool CCur CDbl CStr IsNumeric ToNumber ToText ToWords Val"),
        Functions("Date and time", "CDate CDateTime CTime DateAdd DateDiff DatePart DateSerial DateValue Day DayOfWeek Hour IsDate IsDateTime IsTime Minute Month MonthName Second TimeSerial Weekday WeekdayName Year"),
        Functions("Date constructors", "Date DateTime Time", "Crystal"),
        Functions("Ranges", "HasLowerBound HasUpperBound IncludesLowerBound IncludesUpperBound"),
        Functions("Arrays", "Array UBound", "Basic"),
        Functions("Arrays", "UBound", "Crystal"),
        Functions("Summaries", "Average Count Maximum Minimum PopulationStdDev PopulationVariance StdDev Sum Variance"),
        Functions("Financial", "DDB FV IRR NPV Pmt PV Rate SLN SYD"),
        Functions("Logic", "IIf IsNull"),
        Functions("Colors", "Color RGB"),
        Functions("Groups", "GroupName", reportOnly: true),
        Functions("Evaluation order", "EvaluateAfter", reportOnly: true),
        Words("Functions", "Current date and time", "CurrentDate CurrentDateTime CurrentTime Now PrintDate PrintTime Today", true),
        Functions("Adjacent records", "Previous Next PreviousIsNull NextIsNull", "Crystal", true),
        Functions("Adjacent records", "PreviousValue NextValue PreviousIsNull NextIsNull", "Basic", true),
        Words("Functions", "Report and page", "GroupNumber GroupSelection ModificationDate ModificationTime OnFirstRecord OnLastRecord PageNofM PageNumber RecordNumber RecordSelection TotalPageCount", true),
        Words("Functions", "Evaluation time", "BeforeReadingRecords WhileReadingRecords WhilePrintingRecords", true),
        Operators("Arithmetic", "+ - * / ^ Mod"),
        Operators("Ranges", "To _To To_ _To_"),
        Operators("Comparison", "= <> < <= > >="),
        Operators("Boolean", "And Or Not Xor"),
        Operators("Strings", "&"),
        Operators("Assignment", ":=", "Crystal"),
        Words("Operators", "Constants", "True False")
    ];

    internal static IReadOnlyList<FormulaComponentGroup> ForReport(ReportLayout layout)
    {
        var groups = new List<FormulaComponentGroup>();
        static FormulaComponent Field(string source) => new(source, "{" + source + "}");
        void Add(string pane, string category, IEnumerable<FormulaComponent> items)
        {
            var ordered = items.DistinctBy(i => i.Insert, StringComparer.OrdinalIgnoreCase)
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (ordered.Length > 0) groups.Add(new(pane, category, ordered));
        }

        static string TableName(string field)
        {
            int dot = field.LastIndexOf('.');
            return dot > 0 ? field[..dot] : "Database fields";
        }
        var databaseFields = layout.DatabaseFields.Concat(layout.ReportFields
            .Where(f => f.Kind == NativeDatabasePicture.FieldKind).Select(f => f.Source));
        foreach (var table in databaseFields.GroupBy(TableName, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            Add("Report Fields", table.Key, table.Select(source =>
                new FormulaComponent(source[(source.LastIndexOf('.') + 1)..], "{" + source + "}")));

        Add("Report Fields", "Formula fields", layout.ReportFields.Where(f => f.Kind == "Formula").Select(f => Field(f.Source))
            .Concat(layout.Scripts.Where(s => s.Kind == "Formula field").Select(s => Field("@" + s.Name))));
        Add("Report Fields", "Parameter fields", layout.ReportFields.Where(f => f.Kind == "Parameter").Select(f => Field(f.Source)));
        Add("Report Fields", "Running totals", layout.ReportFields.Where(f => f.Kind == "Running total").Select(f => Field(f.Source)));
        Add("Report Fields", "Special fields", layout.ReportFields.Where(f => f.Kind == "Special" &&
                f.Source is "Page Number" or "Page N of M" or "Print Date" or "Print Time" or "Modification Date" or "Modification Time")
            .Select(f => new FormulaComponent(f.Source, f.Source == "Page N of M" ? "PageNofM" : f.Source.Replace(" ", ""))));
        Add("Report Fields", "Group names", layout.Groups.Where(g => !string.IsNullOrEmpty(g.Field)).Select(g =>
        {
            string interval = g.Interval == null ? "" : ", \"" + g.Interval.ToLowerInvariant() + "\"";
            return new FormulaComponent(g.Interval == null ? g.Field : g.Field + " (" + g.Interval + ")", "GroupName({" + g.Field + "}" + interval + ")");
        }));
        Add("Functions", "Custom functions", layout.Scripts.Where(s => s.Kind == "Custom function").Select(s => new FormulaComponent(s.Name, s.Name + "()")));
        return groups;
    }
}
