using System;
using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class TemplateSummarySource
{
    [DataMember] public string Source { get; set; } = "";
    [DataMember] public bool Numeric { get; set; }
    [DataMember] public bool TextOrDate { get; set; }
    [DataMember] public bool RankedOnly { get; set; }
}

[DataContract]
internal sealed class TemplateSummaryFunction
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public bool NumericOnly { get; set; }
    [DataMember] public string? Argument { get; set; }
    [DataMember] public bool CanBePercentage { get; set; }
    [DataMember] public bool TextAndDates { get; set; }
    [DataMember] public bool Ranked { get; set; }
    internal bool Takes(TemplateSummarySource source) =>
        source.RankedOnly ? Ranked : source.Numeric || !NumericOnly || TextAndDates && source.TextOrDate;
    public override string ToString() => Label;
}

[DataContract]
internal sealed class TemplateRunningTotalOptions
{
    [DataMember] public TemplateSummarySource[] Sources { get; set; } = Array.Empty<TemplateSummarySource>();
    [DataMember] public TemplateSummaryFunction[] Functions { get; set; } = Array.Empty<TemplateSummaryFunction>();
}

[DataContract]
internal sealed class TemplateRunningTotalWhen
{
    [DataMember(EmitDefaultValue = false)] public string? Field { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? Group { get; set; }
    /// <summary>A condition formula that returns True, in <see cref="Syntax"/> (Crystal or Basic).</summary>
    [DataMember(EmitDefaultValue = false)] public string? Formula { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Syntax { get; set; }
}

[DataContract]
internal sealed class TemplateNewRunningTotal
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string Function { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public int? Parameter { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? SecondaryField { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateRunningTotalWhen? Evaluate { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateRunningTotalWhen? Reset { get; set; }
}

[DataContract]
internal sealed class TemplateRunningTotalEntry
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Function { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public bool CanEdit { get; set; }
    [DataMember] public bool CanRename { get; set; }
    [DataMember] public bool CanDelete { get; set; }
    [DataMember] public int? Parameter { get; set; }
    [DataMember] public string? SecondaryField { get; set; }
    [DataMember] public TemplateRunningTotalWhen? Evaluate { get; set; }
    [DataMember] public TemplateRunningTotalWhen? Reset { get; set; }
    [DataMember] public string? ReadOnlyReason { get; set; }
    [DataMember] public string? Restriction { get; set; }
    [DataMember] public string[]? Uses { get; set; }
    [DataMember] public int PlacedCount { get; set; }
}

[DataContract]
internal sealed class TemplateRunningTotalChange
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Action { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? Name { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateNewRunningTotal? Definition { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? NewName { get; set; }
}
