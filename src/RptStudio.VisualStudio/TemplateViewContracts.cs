using System;
using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class TemplateFormatTarget
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int Index { get; set; } = -1;
    [DataMember(EmitDefaultValue = false)] public int? TextElement { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? Section { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? Placement { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Declaration { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Group { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool ChartExpert { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool CrossTabExpert { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool FormatDialog { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool IncludeSections { get; set; }
}
[DataContract]
internal sealed class TemplateNumberStylePreset
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public bool SystemDefaults { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Negative { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Thousands { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? DecimalPlaces { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Rounding { get; set; }
}
[DataContract]
internal class TemplatePropertySheet
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public TemplateProperty[] Properties { get; set; } = Array.Empty<TemplateProperty>();
    [DataMember] public TemplateSectionFormatPage[]? Sections { get; set; }
    [DataMember] public TemplateNumberStylePreset[]? NumberStyles { get; set; }
}
[DataContract]
internal sealed class TemplateSectionFormatPage : TemplatePropertySheet
{
    [DataMember] public int Section { get; set; }
    public override string ToString() => Name;
}
[DataContract]
internal sealed class TemplateProperty
{
    [DataMember] public string Key { get; set; } = "";
    [DataMember] public string Tab { get; set; } = "";
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public string? Value { get; set; }
    [DataMember] public string Input { get; set; } = "";
    [DataMember] public decimal? UnscaledTwips { get; set; }
    [DataMember] public bool Mixed { get; set; }
    [DataMember] public TemplateFormatChoice[]? Choices { get; set; }
    [DataMember] public string? ResultType { get; set; }
    [DataMember] public string? Formula { get; set; }
    [DataMember] public string? Syntax { get; set; }
    [DataMember] public bool? DefaultValuesForNulls { get; set; }
}
[DataContract]
internal sealed class TemplateFormatChoice
{
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public string Value { get; set; } = "";
    public override string ToString() => Label;
}
[DataContract]
internal sealed class TemplatePropertyEdit
{
    [DataMember] public string Key { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? Value { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Formula { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Syntax { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool? DefaultValuesForNulls { get; set; }
}
[DataContract]
internal sealed class TemplateObjectFormat
{
    [DataMember(EmitDefaultValue = false)] public bool AllowDiagonalLines { get; set; }
    [DataMember] public TemplateFormatTarget Target { get; set; } = new();
    [DataMember] public TemplatePropertyEdit[] Properties { get; set; } = Array.Empty<TemplatePropertyEdit>();
    [DataMember(EmitDefaultValue = false)] public TemplateSectionPropertyChange[]? OtherSections { get; set; }
}
[DataContract]
internal sealed class TemplateSectionPropertyChange
{
    [DataMember] public int Section { get; set; }
    [DataMember] public TemplatePropertyEdit[] Properties { get; set; } = Array.Empty<TemplatePropertyEdit>();
}

[DataContract]
internal sealed class TemplatePrintDateAndTime
{
    [DataMember] public bool Current { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Date { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Time { get; set; }
}

[DataContract]
internal sealed class TemplateRecordSortList
{
    [DataMember] public TemplateRecordSort[] Keys { get; set; } = Array.Empty<TemplateRecordSort>();
    [DataMember] public int Unreadable { get; set; }
}

[DataContract]
internal sealed class TemplateRecordSort
{
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string? Direction { get; set; }
    [DataMember] public string? Id { get; set; }
    [DataMember] public bool CanEditDirection { get; set; }
    [DataMember] public string? RankedBy { get; set; }
}
