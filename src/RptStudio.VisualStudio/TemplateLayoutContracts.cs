using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class UpgradeReview
{
    [DataMember(IsRequired = true)] public string Revision { get; set; } = "";
    [DataMember(IsRequired = true)] public string Detail { get; set; } = "";
    [DataMember(IsRequired = true)] public bool HasLosses { get; set; }
}

[DataContract]
internal sealed class UpgradeRequest
{
    [DataMember] public string Source { get; set; } = "";
    [DataMember] public string Target { get; set; } = "";
    [DataMember] public string Revision { get; set; } = "";
    [DataMember] public bool AcceptLosses { get; set; }
}

// Projection of the core layout for the .NET Framework Visual Studio host.
[DataContract]
internal sealed class TemplateLayout
{
    [DataMember] public string? Revision { get; set; }
    [DataMember] public int WriteVersion { get; set; }
    [DataMember] public TemplateArchive? LegacyArchive { get; set; }
    [DataMember] public TemplatePrintDateAndTime? PrintDateAndTime { get; set; }
    // Null when the report's parameters cannot be authored, such as in a legacy archive.
    [DataMember] public TemplateParameterInfo[]? ParameterDefinitions { get; set; }
    [DataMember] public bool CanCreateParameter { get; set; }
    [DataMember] public TemplateRunningTotalOptions? RunningTotalOptions { get; set; }
    [DataMember] public TemplateRunningTotalEntry[]? RunningTotalEntries { get; set; }
    [DataMember] public string? ParameterReadOnlyReason { get; set; }
    [DataMember] public TemplateComponentGroup[]? FormulaVocabulary { get; set; }
    [DataMember] public TemplateComponentGroup[]? FormulaReferences { get; set; }
    [DataMember] public TemplateScriptInfo[] Scripts { get; set; } = Array.Empty<TemplateScriptInfo>();
    [DataMember] public bool CanCreateScript { get; set; }
    [DataMember] public string[] DatabaseFields { get; set; } = Array.Empty<string>();
    [DataMember] public TemplateLinkField[]? SubreportLinkFields { get; set; }
    [DataMember] public TemplateLinkField[]? SubreportSelectionFields { get; set; }
    [DataMember] public TemplateFieldChoice[] ReportFields { get; set; } = Array.Empty<TemplateFieldChoice>();
    [DataMember] public TemplateBinding[] Bindings { get; set; } = Array.Empty<TemplateBinding>();
    [DataMember] public TemplateSubreport[] Subreports { get; set; } = Array.Empty<TemplateSubreport>();
    [DataMember] public int WidthTwips { get; set; }
    [DataMember] public Dictionary<string, TemplatePicture> Pictures { get; set; } = new();
    [DataMember] public string[] GroupFields { get; set; } = Array.Empty<string>();
    [DataMember] public string[] GroupDateFields { get; set; } = Array.Empty<string>();
    [DataMember] public Dictionary<string, string[]> GroupFieldIntervals { get; set; } = new();
    [DataMember] public string[] GroupSumFields { get; set; } = Array.Empty<string>();
    // Null when the report cannot take a new cross-tab.
    [DataMember] public TemplateCrossTabFields? CrossTabFields { get; set; }
    [DataMember] public TemplateSummarySource[] SummarySources { get; set; } = Array.Empty<TemplateSummarySource>();
    [DataMember] public TemplateSummaryFunction[] SummaryFunctions { get; set; } = Array.Empty<TemplateSummaryFunction>();
    [DataMember] public bool CanSummarizeReport { get; set; }
    [DataMember] public TemplateGroup[] Groups { get; set; } = Array.Empty<TemplateGroup>();
    // Null when the design defines no record or summary sort.
    [DataMember] public TemplateRecordSortList? RecordSorts { get; set; }
    [DataMember] public string[]? RecordSortFields { get; set; }
    [DataMember] public TemplateSection[] Sections { get; set; } = Array.Empty<TemplateSection>();
}

[DataContract]
internal sealed class TemplateComponentGroup
{
    [DataMember] public string Pane { get; set; } = "";
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string? Syntax { get; set; }
    [DataMember] public bool ReportOnly { get; set; }
    [DataMember] public TemplateComponent[] Items { get; set; } = Array.Empty<TemplateComponent>();
}

[DataContract]
internal sealed class TemplateComponent
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Insert { get; set; } = "";
}

[DataContract]
internal sealed class TemplateGroup
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string Order { get; set; } = "";
    [DataMember] public string? Interval { get; set; }
    [DataMember] public string[]? Intervals { get; set; }
    [DataMember] public bool CanEditOrder { get; set; }
    [DataMember] public bool CanSetOrder { get; set; }
    // The N of a stored Top N or Bottom N that can change in place. Null for every other group.
    [DataMember] public int? EditableRankCount { get; set; }
    // The summed field that can rank an unranked group. Null when the group cannot get a ranking.
    [DataMember] public string? RankField { get; set; }
    [DataMember] public bool CanRemoveRank { get; set; }
    [DataMember] public string[]? NamedGroupOperators { get; set; }
    [DataMember] public TemplateGroupOrderDetails? OrderDetails { get; set; }
    [DataMember] public bool CanEditInterval { get; set; }
    [DataMember] public bool CanAddSummary { get; set; }
    [DataMember] public int Level { get; set; }
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public int HeaderSection { get; set; }
}

[DataContract]
internal sealed class TemplateGroupSummary
{
    [DataMember] public string GroupId { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string Function { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public int? Parameter { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool WholeReport { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? PercentageOf { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? SecondaryField { get; set; }
}

[DataContract]
internal sealed class TemplateArchive
{
    [DataMember] public string[] DeclaredControls { get; set; } = Array.Empty<string>();
    [DataMember] public TemplateLegacyFields? Fields { get; set; }
    [DataMember] public TemplateLegacyLayout? Layout { get; set; }
}

[DataContract]
internal sealed class TemplateLegacyLayout
{
    [DataMember] public int Areas { get; set; }
    [DataMember] public int Sections { get; set; }
    [DataMember] public int Objects { get; set; }
    [DataMember] public string? Problem { get; set; }
    [DataMember] public TemplateLegacySection[]? SectionList { get; set; }
}

[DataContract]
internal sealed class TemplateLegacySection
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string? Label { get; set; }
    [DataMember] public int Objects { get; set; }
    [DataMember] public int? HeightTwips { get; set; }
}

[DataContract]
internal sealed class TemplateLegacyFields
{
    [DataMember] public TemplateLegacyDatabaseField[] Database { get; set; } = Array.Empty<TemplateLegacyDatabaseField>();
    [DataMember] public TemplateLegacyFormula[]? Formulas { get; set; }
}

[DataContract]
internal sealed class TemplateLegacyDatabaseField
{
    [DataMember] public string Source { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
}

[DataContract]
internal sealed class TemplateLegacyFormula
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
}

[DataContract]
internal sealed class TemplateFormatRule
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Property { get; set; } = "";
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public string Formula { get; set; } = "";
    [DataMember] public string Syntax { get; set; } = "";
}

[DataContract]
internal sealed class TemplateCrossTabFields
{
    [DataMember] public string[] Levels { get; set; } = Array.Empty<string>();
    [DataMember] public string[] Numbers { get; set; } = Array.Empty<string>();
    [DataMember] public string[] Counted { get; set; } = Array.Empty<string>();
}

[DataContract]
internal sealed class TemplateSection
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public bool CanInsert { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public int HeightTwips { get; set; }
    [DataMember] public bool Suppressed { get; set; }
    [DataMember] public string? BackColor { get; set; }
    [DataMember] public string? BackColorFormula { get; set; }
    [DataMember] public TemplateFormatRule[]? FormatRules { get; set; }
    [DataMember] public TemplateObject[] Objects { get; set; } = Array.Empty<TemplateObject>();
}

[DataContract]
internal sealed class TemplateObject
{
    [DataMember] public TemplateTextElement[]? TextElements { get; set; }
    [DataMember] public TemplateTextElement[]? CaptionLines { get; set; }
    [DataMember] public bool CanFormatText { get; set; }
    [DataMember] public bool HasChartExpert { get; set; }
    [DataMember] public int? FormatIndex { get; set; }
    [DataMember] public int? FormulaOrdinal { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string? GridId { get; set; }
    [DataMember] public string? BindingType { get; set; }
    [DataMember] public int? DatabasePictureIndex { get; set; }
    [DataMember] public string? Binding { get; set; }
    [DataMember] public string? Detail { get; set; }
    [DataMember] public string? SuppressFormula { get; set; }
    [DataMember] public string? SuppressSyntax { get; set; }
    [DataMember] public TemplateFormatRule[]? FormatRules { get; set; }
    [DataMember] public string? SubreportId { get; set; }
    [DataMember] public TemplateSubreportFieldLink[]? SubreportLinks { get; set; }
    [DataMember] public TemplateSubreportFieldLink[]? OtherSubreportLinks { get; set; }
    [DataMember] public TemplateSubreportFieldLink[]? SubreportLinkParameters { get; set; }
    [DataMember] public bool CanLinkNewParameter { get; set; }
    [DataMember] public bool CanSetBounds { get; set; }
    [DataMember] public bool CanSetDestination { get; set; }
    [DataMember] public bool CanDelete { get; set; }
    [DataMember] public bool VerticalBoundsReadOnly { get; set; }
    [DataMember] public bool IsDiagonal { get; set; }
    [DataMember] public bool CanDrawDiagonal { get; set; }
    [DataMember] public TemplateGrid? CrossTab { get; set; }
    [DataMember] public TemplateDrawingStyle? DrawingStyle { get; set; }
    [DataMember] public TemplateStroke? Stroke { get; set; }
    [DataMember] public TemplateEndpoint? Endpoint { get; set; }
    [DataMember] public string? PictureId { get; set; }
    [DataMember] public TemplateFont? Font { get; set; }
    [DataMember] public bool WholePointFont { get; set; }
    [DataMember] public TemplateLook? Look { get; set; }
    [DataMember] public string? FormatCommand { get; set; }
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
    [DataMember] public bool Editable { get; set; }
    [DataMember] public bool CanEditParagraphs { get; set; }
    [DataMember] public TemplateBounds Bounds { get; set; } = new();
    [DataMember] public string? FontName { get; set; }
    [DataMember] public double? FontSize { get; set; }
    [DataMember] public bool Bold { get; set; }
    [DataMember] public bool Italic { get; set; }
    [DataMember] public bool Underline { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember] public string? Background { get; set; }
    [DataMember] public string? Alignment { get; set; }
}

[DataContract]
internal sealed class TemplateTextElement
{
    [DataMember] public int Index { get; set; }
    [DataMember] public int Paragraph { get; set; }
    [DataMember] public string Text { get; set; } = "";
    [DataMember] public bool IsField { get; set; }
    [DataMember] public TemplateFont Font { get; set; } = new();
    [DataMember] public string? Color { get; set; }
    internal TemplateObject? Owner { get; set; }
}

[DataContract]
internal sealed class TemplateLook
{
    [DataMember] public int Rotation { get; set; }
    [DataMember] public string? VerticalAlignment { get; set; }
    [DataMember] public int FirstIndent { get; set; }
    [DataMember] public int LeftIndent { get; set; }
    [DataMember] public int RightIndent { get; set; }
    [DataMember] public TemplatePictureFrame? Frame { get; set; }
}

[DataContract]
internal sealed class TemplatePictureFrame
{
    [DataMember] public string? Left { get; set; }
    [DataMember] public string? Right { get; set; }
    [DataMember] public string? Top { get; set; }
    [DataMember] public string? Bottom { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember] public string? Fill { get; set; }
    [DataMember] public bool Shadow { get; set; }
}

[DataContract]
internal sealed class TemplateEndpoint
{
    [DataMember] public int X { get; set; }
    [DataMember] public int Y { get; set; }
    [DataMember] public bool ReversedWidth { get; set; }
    [DataMember] public bool ReversedHeight { get; set; }

    [DataMember] public int? MaxX { get; set; }
    [DataMember] public int? MaxY { get; set; }

    public (long X, long Y, int MaxX, int MaxY) At(TemplateObject obj, TemplateBounds current) =>
        ShapeEndpointRules.At(obj.Kind, obj.VerticalBoundsReadOnly,
            (obj.Bounds.Left, obj.Bounds.Top, obj.Bounds.Width, obj.Bounds.Height),
            (current.Left, current.Top, current.Width, current.Height),
            X, Y, ReversedWidth, MaxX, MaxY);

    public string? Validate(TemplateObject obj, TemplateBounds current) =>
        ShapeEndpointRules.Validate(At(obj, current));
}

[DataContract]
internal sealed class TemplateBounds
{
    [DataMember] public int Left { get; set; }
    [DataMember] public int Top { get; set; }
    [DataMember] public int Width { get; set; }
    [DataMember] public int Height { get; set; }

    public bool SameAs(TemplateBounds other) => Left == other.Left && Top == other.Top && Width == other.Width && Height == other.Height;
}

[DataContract]
internal sealed class TemplateFieldChoice
{
    [DataMember] public string? Kind { get; set; }
    [DataMember] public string Source { get; set; } = "";
    public override string ToString() => Kind == null ? Source : Kind + " · " + Source;
}

[DataContract]
internal sealed class TemplateSubreport
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public TemplateLayout Layout { get; set; } = new();
    public override string ToString() => Name;

    internal static IEnumerable<TemplateSubreport> All(TemplateLayout root) =>
        new TemplateSubreport { Name = "Main report", Layout = root }.WithDescendants();

    private IEnumerable<TemplateSubreport> WithDescendants()
    {
        yield return this;
        foreach (var sub in Layout.Subreports)
            foreach (var document in sub.WithDescendants()) yield return document;
    }
}

[DataContract]
internal sealed class TemplateMeasure
{
    [DataMember] public string Label { get; set; } = "";
}

[DataContract]
internal sealed class TemplateGrid
{
    [DataMember] public TemplateMeasure[] Measures { get; set; } = Array.Empty<TemplateMeasure>();
    [DataMember] public bool CanEditOptions { get; set; }
    [DataMember] public GridSettings Options { get; set; } = new();
}

[DataContract]
internal sealed class GridSettings
{
    [DataMember] public bool ShowGrid { get; set; }
    [DataMember] public bool RowGrandTotals { get; set; }
    [DataMember] public bool ColumnGrandTotals { get; set; }
}

[DataContract]
internal sealed class TemplateStroke
{
    [DataMember] public int Style { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember] public int Twips { get; set; }
    [DataMember] public bool Rising { get; set; }
    [DataMember] public int? EndSection { get; set; }
    [DataMember] public int EndBottom { get; set; }
    [DataMember] public bool EndsAtTop { get; set; }
}

[DataContract]
internal sealed class TemplatePicture
{
    [DataMember] public string? DataUrl { get; set; }
}

[DataContract]
internal sealed class TemplateLinkField
{
    [DataMember] public string Source { get; set; } = "";
    [DataMember] public byte Type { get; set; }
    [DataMember] public byte ParameterType { get; set; }
    [DataMember] public bool CreatesParameter { get; set; }
}

[DataContract]
internal sealed class TemplateSubreportFieldLink
{
    [DataMember] public string Parameter { get; set; } = "";
    [DataMember] public string? Source { get; set; }
    [DataMember] public byte Type { get; set; }
    [DataMember] public bool CanRemove { get; set; }
    [DataMember] public bool CanSetSelection { get; set; }
    [DataMember] public bool? SelectData { get; set; }
    [DataMember] public string? SelectionField { get; set; }
    public override string ToString() => Source == null ? Parameter + " (unlinked)" : Parameter;
}

[DataContract]
internal sealed class TemplateDrawingStyle
{
    [DataMember] public int Pattern { get; set; }
    [DataMember] public int WidthTwips { get; set; }
    [DataMember] public string Color { get; set; } = "";
    [DataMember] public string? Fill { get; set; }

    public bool SameAs(TemplateDrawingStyle other) => Pattern == other.Pattern && WidthTwips == other.WidthTwips
        && Color == other.Color && Fill == other.Fill;
}

[DataContract]
internal sealed class TemplateFont
{
    [DataMember] public string Family { get; set; } = "";
    [DataMember] public double Size { get; set; }
    [DataMember] public bool Bold { get; set; }
    [DataMember] public bool Italic { get; set; }
    [DataMember] public bool Underline { get; set; }
    [DataMember] public bool Strikeout { get; set; }

    public bool SameAs(TemplateFont other) => string.Equals(Family, other.Family, StringComparison.Ordinal)
        && Size == other.Size && Bold == other.Bold && Italic == other.Italic && Underline == other.Underline && Strikeout == other.Strikeout;
}

[DataContract]
internal sealed class TemplateScriptInfo
{
    [DataMember] public bool? DefaultValuesForNulls { get; set; }
    [DataMember] public int Ordinal { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Syntax { get; set; } = "";
    [DataMember] public string ResultType { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
    public override string ToString() => Kind == "Formula field" ? "@" + Name : Kind == "Custom function" ? Name + "()" : Kind == "Formatting" ? Name + " (" + Ordinal + ")" : Kind;
}

[DataContract]
internal sealed class TemplateBinding
{
    [DataMember] public string Source { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
}
