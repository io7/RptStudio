using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class PrintSnapshot
{
    internal byte[] Source { get; set; } = Array.Empty<byte>();
    [DataMember] public PrintSubreportLink[] Links { get; set; } = Array.Empty<PrintSubreportLink>();
    [DataMember] public string? RefreshedData { get; set; }
    [DataMember] public string? RefreshMessage { get; set; }
    [DataMember] public string? SavedRowsMessage { get; set; }
    [DataMember] public string Pdf { get; set; } = "";
    [DataMember] public string TableGuide { get; set; } = "";
    [DataMember] public string[] Warnings { get; set; } = Array.Empty<string>();
    [DataMember] public PrintRangePrompt[] Ranges { get; set; } = Array.Empty<PrintRangePrompt>();
}

[DataContract]
internal sealed class PrintSubreportLink
{
    [DataMember] public int Page { get; set; }
    [DataMember] public double X { get; set; }
    [DataMember] public double Y { get; set; }
    [DataMember] public double Width { get; set; }
    [DataMember] public double Height { get; set; }
    [DataMember] public string Caption { get; set; } = "";
    [DataMember] public PrintSubreportTarget Target { get; set; } = new();
}

[DataContract]
internal sealed class PrintSubreportTarget
{
    [DataMember] public int Section { get; set; }
    [DataMember] public int Placement { get; set; }
    [DataMember(EmitDefaultValue = false)] public long? StartedAtUnixSeconds { get; set; }
    [DataMember] public Dictionary<string, string?> Parameters { get; set; } = new();
}

[DataContract]
internal sealed class PrintRangePrompt
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Prompt { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
    [DataMember] public bool Multiple { get; set; }
    [DataMember] public bool Discrete { get; set; }
    [DataMember] public PrintInterval[] Values { get; set; } = Array.Empty<PrintInterval>();
}

[DataContract]
internal sealed class PrintInterval
{
    [DataMember] public string? Lower { get; set; }
    [DataMember] public string? Upper { get; set; }
    [DataMember] public bool IncludeLower { get; set; }
    [DataMember] public bool IncludeUpper { get; set; }
}

[DataContract]
internal sealed class PrintJobRequest
{
    [DataMember] public string Printer { get; set; } = "";
    [DataMember] public string Title { get; set; } = "";
    [DataMember] public string? Pages { get; set; }
    [DataMember] public int Copies { get; set; }
    [DataMember] public bool Collate { get; set; }
    [DataMember] public bool FitToPage { get; set; }
    /// <summary>The DEVMODE from the system's print dialog, in base64.</summary>
    [DataMember] public string? Settings { get; set; }
}

[DataContract]
internal sealed class PrintJobOutcome
{
    [DataMember] public string State { get; set; } = "";
    [DataMember] public string Message { get; set; } = "";
}

[DataContract]
internal sealed class PrintPage
{
    [DataMember] public int Number { get; set; }
    [DataMember] public int Count { get; set; }
    [DataMember] public string Image { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
}
