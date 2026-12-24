using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class PreviewRequest
{
    [DataMember(EmitDefaultValue = false)] public int? FormatIndex { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? File { get; set; }
    [DataMember] public int? Measure { get; set; } = 0;
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Data { get; set; } = "";
}

[DataContract]
internal sealed class SuppressCheckRequest
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Formula { get; set; } = "";
}

[DataContract]
internal sealed class PreviewTable
{
    [DataMember] public string[] Headers { get; set; } = Array.Empty<string>();
    [DataMember] public string[][] Rows { get; set; } = Array.Empty<string[]>();
}

[DataContract]
internal sealed class TemplateRow
{
    [DataMember] public RowSection[] Sections { get; set; } = Array.Empty<RowSection>();
    [DataMember] public string[] Diagnostics { get; set; } = Array.Empty<string>();
}

[DataContract]
internal sealed class RowSection
{
    [DataMember] public bool Hidden { get; set; }
    [DataMember] public string? Background { get; set; }
    [DataMember] public RowValue[] Objects { get; set; } = Array.Empty<RowValue>();
}

[DataContract]
internal sealed class RowValue
{
    [DataMember] public Dictionary<string,string>? Styles { get; set; }
    [DataMember] public bool Hidden { get; set; }
    [DataMember] public string? Text { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember] public string? Background { get; set; }
    [DataMember] public bool? Bold { get; set; }
    [DataMember] public bool? Italic { get; set; }
}
