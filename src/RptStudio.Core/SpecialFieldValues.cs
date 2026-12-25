using System.Globalization;
using System.Text.Json;

namespace RptStudio.Core;

/// <summary>
/// When the printed rows were read from their source. The preview data names it as <c>dataDate</c> and <c>dataTime</c>,
/// where null says that nobody knows: a report file does not say when Crystal read the rows that it saved.
/// </summary>
internal readonly record struct DataClock(DateOnly? Date, TimeOnly? Time)
{
    internal static DataClock At(DateTime moment) => new(DateOnly.FromDateTime(moment), new TimeOnly(moment.Hour, moment.Minute, moment.Second));

    /// <summary>The clock that the preview data gives. Rows without one are read now.</summary>
    internal static DataClock Read(JsonElement input, DateTime now)
    {
        var (date, time) = At(now);
        if (input.ValueKind != JsonValueKind.Object) return new(date, time);
        if (input.TryGetProperty("dataDate", out var day))
            date = day.ValueKind == JsonValueKind.Null ? null
                : day.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(day.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                    ? parsed : throw new ArgumentException("Use YYYY-MM-DD for dataDate, or null when it is unknown.");
        if (input.TryGetProperty("dataTime", out var clock))
            time = clock.ValueKind == JsonValueKind.Null ? null
                : clock.ValueKind == JsonValueKind.String && TimeOnly.TryParseExact(clock.GetString(), "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                    ? parsed : throw new ArgumentException("Use HH:mm:ss for dataTime, or null when it is unknown.");
        return new(date, time);
    }

    /// <summary>Stamp a snapshot of rows, so that a later print of the same rows keeps the moment.</summary>
    internal void Write(Utf8JsonWriter json)
    {
        json.WriteString("dataDate", Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        json.WriteString("dataTime", Time?.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
    }
}

/// <summary>A special field whose value a formula gives: a function of the report, or a constant of this print.</summary>
internal readonly record struct SpecialFieldFunction(string Name, byte Type)
{
    // The names are Crystal's own functions for the same values.
    internal static SpecialFieldFunction? Find(string source) => source.ToLowerInvariant() switch
    {
        "print date" => new("PrintDate", 9), "print time" => new("PrintTime", 10),
        "modification date" => new("ModificationDate", 9), "modification time" => new("ModificationTime", 10),
        _ => FindAdded(source)
    };

    /// <summary>The fields that the converter has no expression for, or gives the clock of the print.</summary>
    internal static readonly string[] Added = ["Data Date", "Data Time", "File Creation Date", "File Author", "File Path and Name",
        "Record Selection Formula", "Group Number"];

    internal static SpecialFieldFunction? FindAdded(string source) => source.ToLowerInvariant() switch
    {
        "data date" => new("DataDate", 9), "data time" => new("DataTime", 10),
        "file creation date" => new("FileCreationDate", 9),
        "file author" => new("FileAuthor", 11), "file path and name" => new("Filename", 11),
        "record selection formula" => new("RecordSelection", 11), "group number" => new("GroupNumber", 5),
        _ => null
    };
}

/// <summary>The values of the special fields that a print or preview takes from outside the report's rows.</summary>
internal sealed record SpecialFieldValues(DataClock DataRead, SummaryInformation? Summary = null, string? Path = null)
{
    /// <summary>A subreport reads its rows with the main report. The file's own values belong to the main report.</summary>
    internal bool Subreport { get; private init; }
    internal SpecialFieldValues ForSubreport() => new(DataRead) { Subreport = true };

    /// <summary>The constant of this print as a date, a time or text, or null when the report itself has the value.</summary>
    internal object? Constant(string function) => function switch
    {
        "DataDate" => DataRead.Date ?? (object)"",
        "DataTime" => DataRead.Time ?? (object)"",
        "FileCreationDate" => Summary?.Created is { } created ? DateOnly.FromDateTime(created) : "",
        "FileAuthor" => Summary?.Author ?? "",
        "Filename" => Path ?? "",
        _ => null
    };

    /// <summary>Why a function's field prints nothing, or null when it has a value or is empty in the report itself.</summary>
    internal string? Missing(string function) => function switch
    {
        "DataDate" when DataRead.Date == null => "Data Date prints nothing: a report does not say when its saved rows were read.",
        "DataTime" when DataRead.Time == null => "Data Time prints nothing: a report does not say when its saved rows were read.",
        "FileAuthor" when Subreport => "File Author prints nothing in a subreport. Place it in the main report.",
        "FileCreationDate" when Subreport => "File Creation Date prints nothing in a subreport. Place it in the main report.",
        "Filename" when Subreport => "File Path and Name prints nothing in a subreport. Place it in the main report.",
        "FileCreationDate" when Summary?.Created == null => "File Creation Date prints nothing: the report file has no creation date.",
        "FileAuthor" when Summary is { Author: null } => "File Author" + Unreadable,
        "ReportTitle" when !Subreport && Summary is { Title: null } => "Report Title" + Unreadable,
        "ReportComments" when !Subreport && Summary is { Comments: null } => "Report Comments" + Unreadable,
        "Filename" when string.IsNullOrEmpty(Path) => "File Path and Name prints nothing: this report was not opened from a file.",
        _ => null
    };

    private const string Unreadable = " prints nothing: it cannot be read in the file's properties.";

    /// <summary>The same constant as a formula, and the type of its result.</summary>
    internal static (string Text, byte Type) Formula(object constant) => constant switch
    {
        DateOnly day => (FormattableString.Invariant($"Date ({day.Year}, {day.Month}, {day.Day})"), 9),
        TimeOnly time => (FormattableString.Invariant($"Time ({time.Hour}, {time.Minute}, {time.Second})"), 10),
        _ => ("\"" + ((string)constant).Replace("\"", "\"\"") + "\"", 11)
    };
}
