using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class TemplateNewGroup
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string Order { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? Interval { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? SumField { get; set; }
}

// A new cross-tab: one row and one column field to start, outermost first. The report names it when Name is empty.
[DataContract]
internal sealed class TemplateNewCrossTab
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int Section { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public int Left { get; set; }
    [DataMember] public int Top { get; set; }
    [DataMember] public string[] Rows { get; set; } = Array.Empty<string>();
    [DataMember] public string[] Columns { get; set; } = Array.Empty<string>();
    [DataMember] public string Summarized { get; set; } = "";
    [DataMember] public string Function { get; set; } = "Sum";
}

[DataContract]
internal sealed class TemplateInsertion
{
    [DataMember(EmitDefaultValue = false)] public bool AllowDiagonalLines { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? EndSection { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? EndBottomTwips { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool CreateSubreport { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Report { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? ReportName { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Image { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Binding { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? BindingKind { get; set; }
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int Section { get; set; }
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public TemplateBounds Bounds { get; set; } = new();
}

[DataContract]
internal sealed class TemplateNewClockRequest
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public bool Created { get; set; }
}

[DataContract]
internal sealed class TemplateNewClock
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Design { get; set; } = "";
    [DataMember] public int Day { get; set; }
    [DataMember] public int Seconds { get; set; }
}

[DataContract]
internal sealed class TemplatePictureBinding
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int PictureIndex { get; set; }
    [DataMember] public string Source { get; set; } = "";
}

[DataContract]
internal sealed class TemplateSubreportLinkChange
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Parameter { get; set; } = "";
    [DataMember] public string? Source { get; set; }
    [DataMember] public string Action { get; set; } = "Change";
    [DataMember(EmitDefaultValue = false)] public bool? SelectData { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? SelectionField { get; set; }
}

[DataContract]
internal sealed class TemplateDestination
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public int Section { get; set; }
    [DataMember] public int BottomTwips { get; set; }
}

[DataContract]
internal sealed class TemplateChanges
{
    // The selection belongs to the root layout, even while a subreport is active.
    internal string? Revision { get; set; }
    internal int WriteVersion { get; set; }
    [DataMember] public Dictionary<string, string> Labels { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> Bindings { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, TemplateBounds> Bounds { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, GridSettings> Grids { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, TemplateDrawingStyle> DrawingStyles { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, TemplateFont> Fonts { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> GroupIntervals { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> GroupOrders { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> RecordSortOrders { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> SuppressFormulas { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> FormatFormulas { get; } = new(StringComparer.Ordinal);
    // Each edit replaces its value. Keep independent dictionaries when restoring a history entry.
    internal TemplateChanges Copy()
    {
        var copy = new TemplateChanges { Revision = Revision, WriteVersion = WriteVersion };
        foreach (var item in Labels) copy.Labels.Add(item.Key, item.Value);
        foreach (var item in Bindings) copy.Bindings.Add(item.Key, item.Value);
        foreach (var item in Bounds) copy.Bounds.Add(item.Key, item.Value);
        foreach (var item in Grids) copy.Grids.Add(item.Key, item.Value);
        foreach (var item in DrawingStyles) copy.DrawingStyles.Add(item.Key, item.Value);
        foreach (var item in Fonts) copy.Fonts.Add(item.Key, item.Value);
        foreach (var item in GroupIntervals) copy.GroupIntervals.Add(item.Key, item.Value);
        foreach (var item in GroupOrders) copy.GroupOrders.Add(item.Key, item.Value);
        foreach (var item in RecordSortOrders) copy.RecordSortOrders.Add(item.Key, item.Value);
        foreach (var item in SuppressFormulas) copy.SuppressFormulas.Add(item.Key, item.Value);
        foreach (var item in FormatFormulas) copy.FormatFormulas.Add(item.Key, item.Value);
        return copy;
    }
    public int Count => Bindings.Count + Labels.Count + Bounds.Count + Grids.Count + DrawingStyles.Count + Fonts.Count + GroupOrders.Count + GroupIntervals.Count + RecordSortOrders.Count + SuppressFormulas.Count + FormatFormulas.Count;
}

[DataContract]
internal sealed class TemplateWrite
{
    [DataMember] public string Revision { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public TemplateChanges? Changes { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateInsertion? Insert { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateNewGroup? InsertGroup { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateNewCrossTab? InsertCrossTab { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateGroupSummary? InsertSummary { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? DeleteControl { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateDestination? SetDrawingDestination { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateSubreportLinkChange? SetSubreportLink { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateSubreportLinkChange[]? SetSubreportLinks { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateObjectFormat? SetObjectFormat { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateTextContent? SetTextContent { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplatePrintDateAndTime? SetPrintDateAndTime { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateParameterChange? SetParameter { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateNewRunningTotal? InsertRunningTotal { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateRunningTotalChange? SetRunningTotal { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateGroupOrderChange? SetGroupOrder { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateRecordSortChange? SetRecordSort { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateScript? SetScript { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplatePictureBinding? SetDatabasePictureField { get; set; }
}

[DataContract]
internal sealed class TemplateRecordSortChange
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Action { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? Id { get; set; }
}

// The order of an existing group: Ascending, Descending, Specified (named groups) or Formula.
// Top or Bottom, with a rank count, ranks the group or changes its ranking. Unranked removes the ranking and takes no details.
[DataContract]
internal sealed class TemplateGroupOrderChange
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Group { get; set; } = "";
    [DataMember] public string Order { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public TemplateGroupOrderDetails? Details { get; set; }
}

[DataContract]
internal sealed class TemplateGroupOrderDetails
{
    [DataMember(EmitDefaultValue = false)] public TemplateNamedGroup[]? Named { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Others { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? OthersName { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Formula { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Syntax { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? RankCount { get; set; }
}

[DataContract]
internal sealed class TemplateNamedGroup
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Operator { get; set; } = "Equal";
    [DataMember] public string Value { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? To { get; set; }
}

[DataContract]
internal sealed class TemplateScript
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public int? Ordinal { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Syntax { get; set; } = "Crystal";
    [DataMember] public string ResultType { get; set; } = "Auto";
    [DataMember] public string Kind { get; set; } = "Formula field";
    [DataMember(EmitDefaultValue = false)] public bool? DefaultValuesForNulls { get; set; }
    [DataMember] public string Text { get; set; } = "";
}
