using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Model.Fields;
using System.Globalization;
using System.Text.Json.Serialization;

namespace RptStudio.Core;

public sealed record LayoutObject(string Name, string Kind, string Text, bool Editable,
    ObjectBounds Bounds, string? FontName, double? FontSize, bool Bold, bool Italic,
    bool Underline, string? Color, string? Background, string Alignment)
{
    public string Id { get; init; } = "";
    public int? FormatIndex { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanEditParagraphs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LayoutTextElement>? TextElements { get; init; }
    /// <summary>The lines of a caption that differ in font or color. The editors still edit such a caption as one text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LayoutTextElement>? CaptionLines { get; init; }
    internal IReadOnlyList<LayoutTextElement>? PrintedElements => TextElements ?? (NativeTextContent.PrintsLinesApart(this) ? CaptionLines : null);
    /// <summary>The runs to print where the converter alone gives them the font of another one.</summary>
    internal IReadOnlyList<LayoutTextElement>? LostElements => TextElements ?? (NativeTextContent.PrintsLinesApart(this, always: true) ? CaptionLines : null);
    /// <summary>Edit Text Object can change the styles and the fields inside this text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanFormatText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FormulaOrdinal { get; init; }
    internal PlacedParameter? PlacedParameter { get; init; }
    internal int? RecordNumberIndex { get; init; }
    internal (string Source, int ModelIndex)? PlacedSpecial { get; init; }
    internal string? TemporalFormat { get; init; }
    internal NumberDisplay? NumberDisplay { get; init; }
    internal string? NumberPattern { get; init; }
    internal string? NumberLanguage { get; init; }
    internal BooleanDisplay? BooleanDisplay { get; init; }
    internal TemporalDisplay? TemporalDisplay { get; init; }
    // The function that gives a placed special field its value (see PlacedSpecialFields).
    internal (string Function, byte Type, int ModelIndex)? PlacedFunction { get; init; }
    // A placed running total's display format for each type its operation can give.
    internal IReadOnlyDictionary<byte, string?>? RunningTotalFormats { get; init; }
    internal (string Source, int ModelIndex)? RecoveredRunningTotal { get; init; }
    internal bool CanRename { get; init; }
    public string FormatCommand => Kind switch
    {
        "OLE object" => "Format Graphic",
        "OLAP grid" => "Format OLAP Grid",
        "Map" => "Format Map",
        _ => "Format Object"
    };
    public string? GridId { get; init; }
    public bool CanSetBounds { get; init; }
    public bool CanSetDestination { get; init; }
    public bool CanDelete { get; init; }
    public bool VerticalBoundsReadOnly { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDiagonal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanDrawDiagonal { get; init; }
    public string? BindingType { get; init; }
    public string? Binding { get; init; }
    internal (string Source, int ModelIndex)? PlacedSummary { get; init; }
    internal (PrintedSummary Definition, int ModelIndex)? PrintedSummary { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DatabasePictureIndex { get; init; }
    public string? SubreportId { get; init; }
    internal string? StoredSubreportName { get; init; }
    internal bool CanRenameSubreport { get; init; }
    internal ReportFormula? OnDemandCaption { get; init; }
    internal string? PreviewTabCaptionField { get; init; }
    internal NativeSubreportFormat? SubreportFormat { get; init; }
    internal ObjectLinkFormat? LinkFormat { get; init; }
    internal bool SuppressIfDuplicated { get; init; }
    internal bool KeepObjectTogether { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SubreportFieldLink>? SubreportLinks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SubreportLinkParameter>? SubreportLinkParameters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SubreportFieldLink>? OtherSubreportLinks { get; init; }
    internal NativeSubreportLink.Table? LinkTable { get; init; }
    /// <summary>A link on this placement can create its child parameter.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanLinkNewParameter { get; init; }
    public string? Detail { get; init; }
    internal string? MapValue { get; init; }
    public CrossTabDefinition? CrossTab { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OlapGridDefinition? OlapGrid { get; init; }
    public ChartDefinition? Chart { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasChartExpert => Chart != null;
    public string? PictureId { get; init; }
    public ReportFont? Font { get; init; }
    /// <summary>Rotation, vertical alignment, field indents and picture borders; null when all have their defaults.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ObjectLook? Look { get; init; }
    public bool WholePointFont { get; init; }
    public bool Suppressed { get; init; }
    public string? SuppressFormula { get; init; }
    /// <summary>"Crystal" or "Basic" when the stored Suppress formula can be edited.</summary>
    public string? SuppressSyntax { get; init; }
    internal ReportFormula? StoredSuppression { get; init; }
    internal string? ConditionalBorderColor { get; init; }
    internal IReadOnlyList<FormatRule>? StoredFormatRules { get; init; }
    // SP40 renders a text object's saved run font even when an older file contains font formulas.
    // A turned object does not grow: SAP's user guide says that rotation clears Can Grow.
    internal IEnumerable<FormatRule> AppliedFormatRules => (Kind is "Text" or "Field heading"
        ? (StoredFormatRules ?? []).Where(r => r.Property is not ("FontName" or "FontSize" or "FontStyle" or "FontColor" or "Underline" or "Strikeout"))
        : StoredFormatRules ?? []).Where(r => r.Property != "CanGrow" || Look is not { Rotation: not 0 });
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FormatRule>? FormatRules
    {
        get => FormatRule.InlineRules(StoredFormatRules);
        init => StoredFormatRules = value;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DrawingStyle? DrawingStyle { get; init; }
    public LayoutStroke? Stroke { get; init; }
    public ShapeEndpoint? Endpoint { get; init; }
}

public sealed record ShapeEndpoint(int X, int Y, bool ReversedWidth, bool ReversedHeight)
{
    public int MaxX => int.MaxValue;
    public int MaxY => int.MaxValue;
}
public sealed record LayoutStroke(string? Color, int Twips, bool Rising, int? EndSection, int EndBottom, int Style = 1, bool EndsAtTop = false);
public sealed record LayoutSection(string Name, int HeightTwips, bool Suppressed, IReadOnlyList<LayoutObject> Objects)
{
    public string Id { get; init; } = "";
    internal int FileIndex { get; init; }
    internal bool CollapsedBlankFooter { get; init; }
    public bool CanInsert { get; init; }
    public string? SuppressFormula { get; init; }
    public string? BackColor { get; init; }
    public string? BackColorFormula { get; init; }
    internal IReadOnlyList<FormatRule>? StoredFormatRules { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FormatRule>? FormatRules
    {
        get => FormatRule.InlineRules(StoredFormatRules);
        init => StoredFormatRules = value;
    }
}
public sealed record LayoutBinding(string Source, string Type);

/// <summary>Row and column fields, and the fields to summarize: numbers, or any field for a count.</summary>
public sealed record CrossTabInsertFields(IReadOnlyList<string> Levels, IReadOnlyList<string> Numbers, IReadOnlyList<string> Counted);
public sealed record LayoutParameter(string Name, string DataType, string? DefaultValue, string? PromptText = null);
public sealed record LayoutSubreport(string Id, string Name, ReportLayout Layout);

public sealed record ReportLayout(int WidthTwips, IReadOnlyList<LayoutSection> Sections)
{
    // Controls in the main report and its subreports share the root revision.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Revision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WriteVersion { get; init; }
    public LegacyArchive? LegacyArchive { get; init; }
    public IReadOnlyList<string> DatabaseFields { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SubreportLinkField>? SubreportLinkFields { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SubreportLinkField>? SubreportSelectionFields { get; init; }
    public IReadOnlyList<string> GroupFields { get; init; } = [];
    public IReadOnlyList<string> GroupDateFields { get; init; } = [];
    // The intervals each of GroupDateFields offers: calendar ones, time-of-day ones or both.
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GroupFieldIntervals { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();
    public IReadOnlyList<string> GroupSumFields { get; init; } = [];
    /// <summary>The fields a new cross-tab can group by and summarize; null when this report cannot take one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossTabInsertFields? CrossTabFields { get; init; }
    public IReadOnlyList<SummarySource> SummarySources { get; init; } = [];
    public IReadOnlyList<GroupSummaryFunction> SummaryFunctions { get; init; } = [];
    public bool CanSummarizeReport { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FormulaComponentGroup>? FormulaVocabulary => Revision == null ? null : FormulaComponents.Vocabulary;
    public IReadOnlyList<FormulaComponentGroup> FormulaReferences => FormulaComponents.ForReport(this);
    public bool CanCreateScript { get; init; }
    public IReadOnlyList<LayoutScript> Scripts { get; init; } = [];
    public IReadOnlyList<ReportFieldChoice> ReportFields { get; init; } = [];
    public IReadOnlyList<LayoutGroup> Groups { get; init; } = [];
    /// <summary>The design's sort keys. Null when it defines no record or summary sort.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordSortList? RecordSorts { get; init; }
    /// <summary>Columns that can break ties. Null when the list cannot be changed, empty when all columns are used.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RecordSortFields { get; init; }
    public IReadOnlyList<LayoutBinding> Bindings { get; init; } = [];
    public IReadOnlyList<LayoutParameter> Parameters { get; init; } = [];
    /// <summary>Parameter fields as the Create/Edit Parameter dialog shows them, with what the Field Explorer may do.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LayoutParameterDefinition>? ParameterDefinitions { get; init; }
    public bool CanCreateParameter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParameterReadOnlyReason { get; init; }
    public IReadOnlyList<LayoutRunningTotal> RunningTotals { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunningTotalOptions? RunningTotalOptions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LayoutRunningTotalEntry>? RunningTotalEntries { get; init; }
    internal IReadOnlyList<NativeRunningTotal> RunningTotalDefinitions { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupSelectionFormula { get; init; }
    public IReadOnlyList<LayoutSubreport> Subreports { get; init; } = [];
    public IReadOnlyDictionary<string, PictureResource> Pictures { get; init; } = new Dictionary<string, PictureResource>();
    public IReadOnlyDictionary<string, ReportFormula> Formulas { get; init; } = new Dictionary<string, ReportFormula>();
    internal sealed record SelectionText(string Record, string Group);
    internal SelectionText Selections { get; init; } = new("", "");
    // The field and the date interval of each group, outermost first, and whether each run of records is a group of its own.
    internal IReadOnlyList<(string Field, Majorsilence.Crystal.Model.GroupCondition Condition, bool Original)> GroupLevels { get; init; } = [];
    internal IReadOnlyDictionary<string, ReportFormula> Functions { get; init; } = new Dictionary<string, ReportFormula>();
    internal IReadOnlySet<string> BasicConditions { get; init; } = new HashSet<string>();
    // The formulas that the print added for the totals in other formulas and in format formulas, each with its total.
    internal IReadOnlyDictionary<string, string> SeparatedTotals { get; init; } = new Dictionary<string, string>();
    // A formula can read the total through a separate field that is itself placed in the report.
    internal IReadOnlySet<string> VariableTotals { get; init; } = new HashSet<string>();
    // Formulas that need the print pass to keep the currency in their text.
    internal IReadOnlySet<string> AmountTexts { get; init; } = new HashSet<string>();
    internal FormulaInputs? Inputs { get; init; }
    internal HashSet<string>? ParentParameters { get; init; }
    internal bool IsParentParameter(string name) => ParentParameters is { } links &&
        (links.Contains(name) || name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase));
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrintDateAndTime? PrintDateAndTime { get; init; }
    internal SavedReportClock? FixedPrintClock { get; init; }
    // Puts back the objects whose field the parser cannot read, in another reading of the same report.
    internal Func<ReportDefinition, IReadOnlyList<ReportObject>>? RestoreReferences { get; init; }
    /// <summary>Gives a second reading of the design the formula fields and selections that the parser takes for something else.</summary>
    internal Action<ReportDefinition>? RestoreFormulas { get; init; }
    internal SummaryInformation? Summary { get; init; }
    // Set for one print or preview.
    internal SpecialFieldValues? SpecialValues { get; init; }
    // The formulas that hold a constant of the print, with the special field function that each stands for.
    internal IReadOnlyDictionary<string, string> ConstantFormulas { get; init; } = new Dictionary<string, string>();

    internal static ReportLayout From(ReportDefinition report, ReportDefinitionPart part, bool readDefinitions) =>
        From(report, part, NativeLinkParameter.UniqueIds(part), null, readDefinitions ? NativeParameterAuthoring.LinkedIds(part) : null);

    private static ReportLayout From(ReportDefinition report, ReportDefinitionPart part, HashSet<int> uniqueParameterIds, SavedReportClock? fixedPrintClock,
        HashSet<int>? linkedParameterIds)
    {
        bool restoredFormulas = StoredFormulaFields.Restore(report, part);
        bool restored = Majorsilence.Crystal.Parser.RptParser.RestoreReferences(report, part.Records).Count > 0;
        var sections = NativeShapeModel.PrintOrder(report);
        var shapes = NativeShapeModel.Apply(report, sections, part.Records, embedded: part.Scope.Length > 0);
        var controls = new LayoutControlIndex(part.Controls, shapes);
        var fileOrder = report.Sections.Select((s, i) => (s, i)).ToDictionary(p => p.s, p => p.i);
        var fields = report.Fields.OfType<DatabaseField>().Where(f => !string.IsNullOrEmpty(f.TableName) && !string.IsNullOrEmpty(f.DataType))
            .ToLookup(f => f.TableName + "." + f.ColumnName, StringComparer.OrdinalIgnoreCase);
        var bindingTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in part.Controls.Where(c => c.BindingTailAt >= 0))
        {
            if (fields[c.Reference!].DistinctBy(f => (f.DataType, f.DateOnly, f.TimeOnly, f.Currency)).Count() != 1) continue;
            var f = fields[c.Reference!].First();
            bindingTypes[c.Reference!] = f.DateOnly ? "Date" : f.TimeOnly ? "Time" : f.Currency ? "Currency" : f.DataType;
        }
        part.ReadFieldsAndFormatRules(report);
        var namedTypes = part.Formulas.OfType<NativeFormula>().Where(f => f.Purpose == 0)
            .Select(f => KeyValuePair.Create("@" + f.Name, ReportScripts.ResultKind(f.ResultCode)));
        var header = NativeSubreportDirectory.Read(part.Records.FirstOrDefault());
        // An embedded report uses its parent's print clock even when its own file has a fixed one.
        if (part.Scope.Length == 0) fixedPrintClock = header?.FixedPrintClock;
        var inputs = new FormulaInputs(report, new(part.DatabaseTypes, report.ConvertDatabaseNulls), namedTypes, header?.Modification,
            NativeLinkParameter.Prompts(part, part.Scope.Length > 0 || part.Children.Count > 0 ? uniqueParameterIds : null));
        part.ScriptTypes = inputs.Types;
        var linkSources = NativeSubreportLink.Sources(part);
        var linkParameterTypes = new HashSet<byte>();
        bool canLinkNew = false;
        var children = new Dictionary<int, LayoutSubreport>();
        var gridCells = part.Controls.Where(c => c.GridId is not null).ToLookup(c => c.GridId);
        var groupLabels = NativeGroupOrder.Labels(report);

        NativeFormula? Suppression(ControlRecord? control, string? formula) =>
            control != null && formula != null && part.Conditions.TryGetValue(control, out var stored) && stored.Text == formula
                ? stored : null;

        var nativeTotals = NativeRunningTotals.Read(part);
        var totalsByName = nativeTotals.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
        var describedTotals = report.Fields.OfType<RunningTotalField>()
            .Select(field => LayoutRunningTotal.From(field, totalsByName.GetValueOrDefault(field.Name.TrimStart('#')))).ToArray();
        var runningTotals = describedTotals.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<FormatRule>? ObjectRules(ControlRecord? control) =>
            control != null && part.ObjectFormatRules.TryGetValue(control, out var list) && list.Count > 0
                ? list.Select(r => r.Describe(part.IsShared(r.Formula))).ToArray() : null;

        // What a summary's caption leaves out: the total a percentage divides by, and the second field.
        string Inputs(PrintedSummary summary)
        {
            string total = summary.ShareOf switch
            {
                0 => " · Share of the report total",
                int number when groupLabels.TryGetValue(number - 1, out var outer) => " · Share of the total for each " + outer.Text,
                _ => ""
            };
            return total + (summary.Second is { } second ? " · Second field " + second : "");
        }

        var reportNumbers = string.IsNullOrEmpty(report.Language) ? CultureInfo.CurrentCulture.NumberFormat :
            CultureInfo.GetCultureInfo(report.Language).NumberFormat;

        LayoutObject NumberFormat(LayoutObject item, ControlRecord control, ObjectFormat format)
        {
            byte? fieldType = part.FieldType(control);
            if (fieldType is <= 7)
            {
                bool hasRule = item.StoredFormatRules?.Any(rule => FormatProperties.IsNumericFormatProperty(rule.Property)) == true;
                var nd = NumberDisplay.Read(part.Records, control, fieldType, part.Formulas, format,
                    reserveRoom: control.GridId == null, reportNumbers: reportNumbers);
                if (nd != null && (hasRule || nd.HasDynamicFormulas || nd.NeedsPrintOverride))
                    return item with { NumberDisplay = nd, NumberPattern = format.FormatString, NumberLanguage = report.Language };
            }
            if (fieldType == 8 && BooleanDisplay.Read(part.Records, control, fieldType, part.Formulas) is { NeedsFormatting: true } bd)
                return item with { BooleanDisplay = bd };
            if (fieldType is 9 or 10 or 15 && TemporalDisplay.Read(part.Records, control, fieldType, part.Formulas) is { } td)
                return item with { TemporalDisplay = td, NumberLanguage = report.Language };
            return item;
        }

        // A sum binds to the summary or running-total pool. Select the numeric
        // format of its result without treating that placement as an editable
        // database field. Other totals keep their existing print path.
        LayoutObject SumFormat(LayoutObject item, ControlRecord control, ObjectFormat format, int? input, bool allowPageSymbol = true)
        {
            if (part.Scope.Length != 0 || item.NumberDisplay != null || input is not (>= 0 and <= 7)) return item;
            byte type = input == 7 ? (byte)7 : (byte)6;
            if (item.RunningTotalFormats?.GetValueOrDefault(type) is { } pattern)
                format = format with { FormatString = pattern };
            var display = NumberDisplay.Read(part.Records, control, type, part.Formulas, format, reportNumbers: reportNumbers);
            if (!allowPageSymbol && display is { OneSymbolPerPage: true })
                display = display with { OneSymbolPerPage = false };
            return display is { HasDynamicFormulas: false } &&
                (display.HasCustomSeparators || display.HasStaticOneSymbolPerPage || display.HasStaticRounding)
                ? item with { NumberDisplay = display, NumberPattern = format.FormatString, NumberLanguage = report.Language }
                : item;
        }

        IEnumerable<LayoutObject> Describe(ReportObject obj, int sectionIndex, int modelIndex)
        {
            var (kind, text) = obj switch
            {
                TextObject t => ("Text", t.Text), FieldObject f => ("Field", "{" + f.FieldName + "}"),
                LineObject => ("Line", ""), BoxObject => ("Box", ""), SubreportObject s => ("Subreport", s.SubreportName),
                ImageObject image => (image.Source == ImageSourceKind.Database ? "BLOB field" : "Picture", obj.Name),
                ChartObject => ("Chart", obj.Name),
                CrossTabObject => ("Cross-tab", obj.Name), _ => ("Object", obj.Name)
            };
            if (controls.DeferGraphic(obj, sectionIndex, kind)) yield break;
            var (control, name) = controls.Match(obj, sectionIndex, kind);
            var suppression = Suppression(control, obj.SuppressFormula);
            var display = Make(part, control, name, kind, text, obj.Bounds, obj.Format) with {
                Suppressed = obj.SuppressOverride == true, SuppressFormula = obj.SuppressFormula, SuppressSyntax = suppression != null && !part.IsShared(suppression) ? suppression.Syntax : null,
                StoredSuppression = suppression?.Expression,
                SuppressIfDuplicated = obj is FieldObject { SummaryFunction: null } && obj.Format.SuppressIfDuplicated,
                FormatRules = ObjectRules(control),
                TextElements = control?.TextElements?.Select(e => e.Describe(part, control.Id)).ToArray(),
                CaptionLines = control == null ? null : NativeTextContent.CaptionLines(part, control),
                CanFormatText = control != null && NativeTextContent.CanEdit(part, control) };
            if (control != null && obj is FieldObject) display = NumberFormat(display, control, obj.Format);
            // The parser drops a border record with only a color. A side formula can still use it.
            if (control != null && obj is FieldObject or TextObject && obj.Format.BorderColor == null &&
                display.StoredFormatRules?.Any(r => r.Property is "LeftLine" or "RightLine" or "TopLine" or "BottomLine") == true &&
                new ObjectFormatting(part, control.FormatIndex).Entries.FirstOrDefault(e => e.Spec.Key == "BorderColor")?.Property.Value is { Length: > 0 } border)
                display = display with { ConditionalBorderColor = border };
            if (control != null && (obj is SubreportObject || obj.Format.CanGrow || display.StoredFormatRules?.Any(rule => rule.Property is "CanGrow" or "KeepTogether") == true))
                display = display with { KeepObjectTogether = new ObjectFormatting(part, control.FormatIndex).Entries.FirstOrDefault(e => e.Spec.Key == "KeepTogether")?.Property.Value != "false" };
            if (obj is FieldObject { SummaryFunction: null } && control?.Reference is { Length: > 1 } sourceParameter &&
                sourceParameter.StartsWith('?') && inputs.Prompts.GetValueOrDefault(sourceParameter[1..]) is { Multiple: true, Discrete: true, Range: false } prompt)
            {
                var join = Majorsilence.Crystal.Parser.RptParser.PlacementDateTimeJoin(part.Records, control.Start, control.End);
                display = display with { PlacedParameter = new(prompt, modelIndex,
                    Majorsilence.Crystal.Parser.RptParser.ParameterFieldFormat(part.Records, control.Start, control.End, prompt.NativeType, obj.Format.FormatString), report.Language,
                    Majorsilence.Crystal.Parser.RptParser.PlacementUsesMachineFormats(part.Records, control.Start, control.End), join.Order, join.Separator,
                    prompt.NativeType == 8 ? BooleanDisplay.Read(part.Records, control, 8) : null) };
            }
            if (obj is FieldObject { SummaryFunction: null } && control?.FormulaOrdinal is int ordinal &&
                part.Formulas.ElementAtOrDefault(ordinal) is { Purpose: 0 } formula && ReportScripts.ResultKind(formula.ResultCode) != 0 &&
                string.Equals(control.Reference, "@" + formula.Name, StringComparison.OrdinalIgnoreCase))
                display = display with { FormulaOrdinal = ordinal,
                    TemporalFormat = Majorsilence.Crystal.Parser.RptParser.TemporalFieldFormat(part.Records, control.Start, control.End, formula.ResultCode) };
            if ((report.Sections[sectionIndex].Type == SectionType.Details ||
                 part.Scope.Length == 0 && report.Sections[sectionIndex].Type == SectionType.GroupHeader) &&
                control is { SpecialFieldSlot: not null, Reference: "Record Number" } &&
                obj is FieldObject { SummaryFunction: null, FieldName: "Record Number" })
                display = display with { RecordNumberIndex = modelIndex };
            if (obj is FieldObject { SummaryFunction: null } && control?.Reference is { } placedSpecial &&
                (control.SpecialFieldSlot != null || control.OlderSpecialFieldSlot != null && placedSpecial is "Page Number" or "Total Page Count"))
                display = display with { PlacedSpecial = (placedSpecial, modelIndex) };
            // The converter prints the older form of the other special fields itself.
            if (obj is FieldObject { SummaryFunction: null } && (control?.SpecialFieldSlot ??
                    (SpecialFieldFunction.FindAdded(control?.Reference ?? "") == null ? null : control!.OlderSpecialFieldSlot)) is int slot &&
                part.ReportFields.SpecialFunction(slot, control!.Reference) is { } special)
                display = display with { PlacedFunction = (special.Name, special.Type, modelIndex),
                    TemporalFormat = special.Type is not (9 or 10) ? null :
                        Majorsilence.Crystal.Parser.RptParser.TemporalFieldFormat(part.Records, control.Start, control.End, special.Type),
                    // The parser gives a special field no number format. Its placement stores one.
                    NumberPattern = special.Type > 7 ? null :
                        NumberDisplay.Read(part.Records, control, special.Type, part.Formulas, obj.Format)?.StoredPattern(obj.Format) };
            if (obj is FieldObject { SummaryFunction: { } function } && control?.Reference is { } summary)
            {
                display = display with { Detail = summary };
                if (control.SummarySlot is int summarySlot && part.ReportFields.SummarySource(summarySlot) is { } qualified)
                    display = display with { PlacedSummary = (qualified, modelIndex) };
                // The definition decides the calculation, also when the caption still names another one.
                if (control.SummarySlot is int definedSlot && part.ReportFields.PrintedStatistic(definedSlot) is { } defined)
                    display = display with { Detail = summary + Inputs(defined), PrintedSummary = (defined, modelIndex) };
                // The model drops the table name. Read the full source from the stored reference.
                const string sumPrefix = "Sum of ";
                if (function == AggregateFunction.Sum && report.Sections[sectionIndex].Type is SectionType.GroupFooter or SectionType.ReportFooter &&
                    summary.StartsWith(sumPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    // A sum over a formula has no source column. Its summary slot
                    // still identifies the active number or currency format.
                    var input = part.DatabaseFields.FindDeclared(summary[sumPrefix.Length..])?.NativeType?.Type;
                    var result = control.SummarySlot is int slotIndex ? part.ReportFields.SummaryType(slotIndex) : null;
                    display = SumFormat(display, control, obj.Format, result ?? input,
                        allowPageSymbol: report.Sections[sectionIndex].Type == SectionType.GroupFooter && input != null);
                }
            }
            else if (obj is FieldObject { SummaryFunction: null } &&
                control is { SummarySlot: int statisticSlot, Reference: { } statisticSummary } &&
                part.ReportFields.PrintedStatistic(statisticSlot) is { } statistic)
            {
                display = display with { Detail = statisticSummary + Inputs(statistic), PrintedSummary = (statistic, modelIndex) };
                // The parser does not recognize every summary caption, so it
                // can miss the number format stored on a formula statistic.
                if (statistic is { Problem: null, Source: ['@', ..], ShareOf: null } && obj.Format.FormatString == null &&
                    part.ReportFields.SummaryType(statisticSlot) is byte result)
                    display = display with { NumberPattern = NumberDisplay.Read(part.Records, control, result, part.Formulas, obj.Format)?.StoredPattern(obj.Format) };
                if (part.ReportFields.SummarySource(statisticSlot) is { } qualified)
                    display = display with { PlacedSummary = (qualified, modelIndex) };
            }
            // The general parser splits a dotted reference at the first period and skips
            // non-ASCII names. A native pool-9 placement still identifies the complete name.
            if (obj is FieldObject { SummaryFunction: null } parsedField &&
                control is { RunningTotalSlot: int slotNumber, Reference: { } reference } &&
                reference.StartsWith('#') && reference != parsedField.FieldName && part.ReportFields.IsRunningTotal(reference, slotNumber) &&
                totalsByName.ContainsKey(reference[1..]))
                display = display with { Text = "{" + reference + "}", RecoveredRunningTotal = (reference, modelIndex) };
            if (obj is FieldObject fieldObj && (display.RecoveredRunningTotal?.Source ?? fieldObj.FieldName) is { } totalName &&
                totalName.StartsWith('#') && runningTotals.TryGetValue(totalName[1..], out var rt))
            {
                display = display with { Detail = rt.Detail };
                if (control != null)
                    display = display with { RunningTotalFormats = RunningTotalTypes.ToDictionary(type => type, type =>
                        Majorsilence.Crystal.Parser.RptParser.RunningTotalFieldFormat(part.Records, control.Start, control.End, type, MachineCurrency)) };
                if (control != null && report.Sections[sectionIndex].Type == SectionType.Details &&
                    totalsByName.GetValueOrDefault(totalName[1..]) is { Operation: 0 } total)
                    display = SumFormat(display, control, obj.Format, total.SummarizedType);
            }
            if (control is { BindingTailAt: >= 0, Reference: { } source } && bindingTypes.TryGetValue(source, out var type))
                display = display with { BindingType = type };
            if (obj is ShapeObject shape)
            {
                bool canMove = shapes.TryGetValue(shape, out var matched) && matched.CanMove;
                int tail = Array.IndexOf(sections, shape.EndSection);
                var f = obj.Format;
                int style = new[] {f.BorderLeft, f.BorderRight, f.BorderTop, f.BorderBottom}.Max();
                bool hasBorder = control is not null && part.Records.FindIndex(control.Start, control.End - control.Start, r => r.Tag == 237) >= 0;
                bool diagonal = NativeShapeModel.IsDiagonalInSap(shape);
                // Historical word-1 lines whose tail names a later section print and read in SP40
                // as horizontal lines at their stored top. Keep the stored tail for inspection and
                // destination edits while telling both editors to draw them flat at their top.
                bool endsAtTop = kind == "Line" && tail >= 0 && control?.Shape?.Word == 1;
                display = display with { Stroke = new(f.BorderColor, f.BorderWidthTwips,
                    !diagonal && !endsAtTop && control?.Rising == true, tail < 0 ? null : tail, shape.EndBottomTwips, hasBorder ? style : 1, endsAtTop),
                    IsDiagonal = diagonal,
                    CanDrawDiagonal = kind == "Line" && canMove && matched.Own && control is
                        { Shape: { Word: 0 or 1, ExtendedEnd: false }, Drawing: not null },
                    CanSetBounds = display.CanSetBounds && canMove &&
                        display.Bounds.Width <= ushort.MaxValue && display.Bounds.Height <= ushort.MaxValue,
                    // Only a vertical line or a box can end below its start or in another section. A line
                    // with a width that ends in another section can move its end back level with its start.
                    CanSetDestination = control?.Shape != null && canMove && (kind != "Line" || display.Bounds.Width == 0 || tail >= 0),
                    VerticalBoundsReadOnly = tail >= 0,
                    Detail = tail >= 0 ? $"Ends in {SectionName(sections[tail])} (section {tail + 1}), {shape.EndBottomTwips} twips from the top. Top and height are fixed." : null };
            }
            if (obj is SubreportObject sub)
            {
                string reportName = sub.ReportName.Length > 0 ? sub.ReportName : sub.SubreportName;
                var format = control == null ? null : NativeSubreportFormat.Read(part, control);
                var caption = format?.OnDemand == true ? format.Caption?.Resolve(part) : null;
                display = display with { Text = reportName, StoredSubreportName = sub.ReportName, SubreportFormat = format,
                    OnDemandCaption = caption?.Expression,
                    PreviewTabCaptionField = format?.TabCaption?.Resolve(part) is { } tab ? "@" + tab.Name : null,
                    Detail = string.Join("\n", sub.Links.Select(p => p.Value + " → " + p.Key)) };
                if (sub.Report is not null && part.Children.TryGetValue(sub.SubdocumentIndex, out var child))
                {
                    if (!children.ContainsKey(sub.SubdocumentIndex))
                        children.Add(sub.SubdocumentIndex, new(child.Scope, reportName, From(sub.Report, child, uniqueParameterIds, fixedPrintClock, linkedParameterIds)));
                    children[sub.SubdocumentIndex].Layout.ParentParameters?.UnionWith(sub.Links.Keys);
                    var links = control == null ? null : NativeSubreportLink.Read(part, control, child, sub.Links, uniqueParameterIds, linkSources);
                    if (links != null)
                    {
                        linkParameterTypes.UnionWith(links.Existing.Select(link => NativeSubreportLink.ParameterType(link.Type)));
                        linkParameterTypes.UnionWith(links.Available.Select(parameter => parameter.Type));
                    }
                    bool canCreate = links != null && children[sub.SubdocumentIndex].Layout.CanCreateParameter;
                    canLinkNew |= canCreate;
                    var editable = links?.Existing.Select(l => l.Parameter).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
                    var otherLinks = sub.Links.Where(l => !editable.Contains(l.Key)).Select(l => new SubreportFieldLink(l.Key, l.Value, 0)).ToArray();
                    display = display with { OtherSubreportLinks = otherLinks.Length > 0 ? otherLinks : null, SubreportId = child.Scope, CanRenameSubreport = NativeSubreport.DocumentName(child) != null, LinkTable = links,
                        SubreportLinks = links?.Existing.Count > 0 ? links.Existing : null,
                        SubreportLinkParameters = links?.Available.Count > 0 ? links.Available : null, CanLinkNewParameter = canCreate };
                }
                else display = display with { Detail = "The embedded design is unavailable." };
            }
            if (obj is CrossTabObject grid && control is not null)
            {
                var cells = gridCells[control.Id].ToArray();
                var definition = CrossTabDefinition.Read(part.Records, control, grid, cells, report.Language,
                    part.ReportFields, part.Formulas, part.DatabaseFields, reportNumbers);
                // The rightmost percentage needs all records of the grid. In a group a report-wide
                // total would include other groups, and the matrix cannot see the enclosing group's rows.
                if (definition.SummaryError == null && definition.Measures.Any(m => m.ColumnPercentage) &&
                    (report.Sections[sectionIndex].Type is not (SectionType.ReportHeader or SectionType.ReportFooter) ||
                     definition.Columns.Count == 0 || definition.Rows.Count == 0))
                    definition = definition with { SummaryError = "A percentage of the column total needs a row and a column in a report header or report footer." };
                yield return display with { CrossTab = definition, Text = "", Detail = definition.Description };
                foreach (var cell in cells)
                {
                    string value = cell.Kind == "Text" ? cell.Display : cell.Reference ?? "";
                    var format = cell.CellFormat(part.Records);
                    var member = Make(part, cell, "", cell.Kind, value, cell.Bounds, format) with { FormatRules = cell.Kind == "Field" ? ObjectRules(cell) : null };
                    yield return NumberFormat(member, cell, format);
                }
            }
            else yield return display;
        }

        LayoutObject Graphic(ControlRecord c)
        {
            string? imageId = c.Embedding?.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var picture = c.Embedding is int index ? part.Pictures.GetValueOrDefault(index) : null;
            var text = c.Chart?.Title ?? c.Label?.Text ?? (c.Kind == "BLOB field" ? "{" + c.Reference + "}" : c.Name);
            var result = Make(part, c, c.Name, c.Kind, text, c.Bounds, new ObjectFormat());
            var parsed = controls.GraphicSource(c);
            // A sparse database picture can be absent from the general parser's placements.
            // Its own native object properties still control visibility in row preview.
            string? condition = parsed?.SuppressFormula ?? part.Conditions.GetValueOrDefault(c)?.Text;
            var suppression = Suppression(c, condition);
            int props = part.Records.FindIndex(c.Start + 2, c.End - c.Start - 2, r => r.Tag == 253);
            bool suppressed = parsed?.SuppressOverride == true || props >= 0 &&
                part.Records[props].ParseChildren().FirstOrDefault(r => r.Tag == 252)?.Data is [0, 0, ..];
            string? mapValue = c.Kind == "Map" ? part.ReportFields.MapValue(c) : null;
            return result with { Chart = part.ReportFields.Chart(c), MapValue = mapValue, PictureId = imageId, Kind = picture?.IsOle == true ? "OLE object" : c.Kind,
                DatabasePictureIndex = c.DatabasePicture is { } blob && part.DatabaseFields.IsDeclaredPicture(blob) ? c.DatabasePictureIndex : null,
                SuppressFormula = condition, Suppressed = suppressed, SuppressSyntax = suppression != null && !part.IsShared(suppression) ? suppression.Syntax : null,
                StoredSuppression = suppression?.Expression,
                FormatRules = ObjectRules(c),
                Detail = c.Kind switch
                {
                    "Chart" when c.Chart is { } chart => string.Join("\n", new[] { chart.Family + " chart", chart.Subtitle,
                        chart.CategoryAxis, chart.ValueAxis }.Where(s => s.Length > 0)),
                    "Map" => c.Reference == null ? null : "Geographic field: " + c.Reference + (mapValue == null ? "" : "\n" + mapValue),
                    "Picture" => picture == null ? $"It {PictureResource.NoPicture}." : picture.Detail,
                    "BLOB field" => "Print preview reads this picture from SQLite or from base64 PNG, JPEG or BMP data in the preview rows.", _ => null
                } };
        }

        var positions = part.Controls.ToDictionary(c => c.Id, c => c.Start);
        foreach (var grid in part.OlapGrids) positions.Add(grid.Id(part.Scope), grid.Start);
        var cubes = part.OlapGrids.ToLookup(g => g.Section);
        LayoutObject[] SectionObjects(Section section)
        {
            int number = fileOrder[section];
            var items = section.Objects.SelectMany((obj, i) => Describe(obj, number, i)).ToList();
            // Some chart families and maps have no object in the general-purpose reader.
            // Insert each native placement at its original drawing order.
            foreach (var control in controls.RemainingGraphics(number))
            {
                int next = items.FindIndex(o => positions.GetValueOrDefault(o.Id, -1) > control.Start);
                items.Insert(next < 0 ? items.Count : next, Graphic(control));
            }
            foreach (var grid in cubes[number])
            {
                int next = items.FindIndex(o => positions.GetValueOrDefault(o.Id, -1) > grid.Start);
                var item = Make(part, null, grid.Name, "OLAP grid", grid.Name, grid.Bounds, new ObjectFormat());
                items.Insert(next < 0 ? items.Count : next,
                    item with { Id = grid.Id(part.Scope), CanRename = grid.ObjectName != null, OlapGrid = grid.Definition, Detail = grid.Description });
            }
            return items.ToArray();
        }

        var bands = sections.Select(section =>
        {
            int idx = fileOrder[section];
            var rules = part.SectionFormatRules.TryGetValue(idx, out var list) && list.Count > 0
                ? list.Select(r => r.Describe(part.IsShared(r.Formula))).ToArray() : null;
            var band = new LayoutSection(SectionName(section), section.HeightTwips, section.Suppress, SectionObjects(section))
            {
                Id = "s" + part.Scope + ":" + idx.ToString(System.Globalization.CultureInfo.InvariantCulture),
                SuppressFormula = section.SuppressFormula,
                BackColor = section.BackColor,
                BackColorFormula = section.BackColorFormula,
                FormatRules = rules,
                FileIndex = idx,
                CanInsert = part.WritableSections.ContainsKey(idx)
            };
            // The parser also marks a blank band suppressed when all its objects are
            // hidden. Crystal still honors its page break unless the section itself is suppressed.
            if (section.Type == SectionType.ReportFooter && section.SuppressBlank && section.Suppress &&
                section.SuppressFormula == null && rules?.Any(rule => rule.Property == "SectionSuppress") != true)
                band = band with { CollapsedBlankFooter = SectionFormatting.Entries(part, band, false)
                    .FirstOrDefault(entry => entry.Spec.Key == "SectionSuppress")?.Property.Value == "false" };
            return band;
        }).ToArray();
        part.GroupInsertion = NativeGroupInsertion.Read(part, report, sections, nativeTotals);
        part.SummaryPool = report.Groups.Count > 0 ? NativeGroupSummary.Read(part, report) : null;
        part.ReportSummaryFooter = sections.Select((section, i) => (section, i))
            .Where(p => p.section.Type == SectionType.ReportFooter &&
                part.WritableSections.TryGetValue(bands[p.i].FileIndex, out var written) && part.SummaryPool?.CanPlace(written) == true)
            .Select(p => (int?)p.i).FirstOrDefault();
        var page = report.Page;
        var nativeFormulas = StoredFormula.Read(part.Records).ToArray();
        var byName = nativeFormulas.ToLookup(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var scripts = ReportScripts.Describe(part);
        string recordSelection = report.RecordSelectionFormula ?? "";
        string? storedRecord = scripts.FirstOrDefault(s => s.Kind == "Record selection" && s.Name == "Record_Selection")?.Text;
        if (!string.IsNullOrWhiteSpace(storedRecord))
            recordSelection = string.IsNullOrWhiteSpace(recordSelection) ? storedRecord : $"({recordSelection}) And ({storedRecord})";
        string? groupSelection = !string.IsNullOrWhiteSpace(report.GroupSelectionFormula) ? report.GroupSelectionFormula :
            scripts.FirstOrDefault(s => s.Kind == "Group selection" && !string.IsNullOrWhiteSpace(s.Text))?.Text;
        var parameterAuthoring = linkedParameterIds == null ? default : ParameterAuthoring(part, linkedParameterIds, report);
        var groups = NativeGroupOrder.Describe(report, part, sections, bands);
        var sorts = RecordSortList.Describe(report, part, groups);
        if (NativeRecordSorts.ReadBlock(part, sorts, groups) is { } block)
        {
            part.RecordSortWriter = NativeRecordSorts.Read(part, sorts, groups, block);
            if (linkedParameterIds != null && block.SummaryCount > 0) NativeGroupRank.Describe(part, report, groups, block);
        }
        var runningTotalOptions = linkedParameterIds == null ? null : RunningTotalOptions.For(part, nativeTotals, describedTotals);
        LayoutRunningTotalEntry[]? runningTotalEntries = null;
        if (linkedParameterIds != null && (runningTotalOptions != null || describedTotals.Length > 0))
        {
            var scopedControls = bands.SelectMany(s => s.Objects).Where(o => o.Id.Length > 0).ToDictionary(o => o.Id, StringComparer.Ordinal);
            var rtAuthoring = NativeRunningTotalAuthoring.Read(part, null, runningTotalOptions, nativeTotals, describedTotals, groups);
            if (rtAuthoring.Problem == null) runningTotalEntries = rtAuthoring.DescribeEntries(scopedControls);
        }
        return new(page.WidthTwips - page.LeftMarginTwips - page.RightMarginTwips, bands) { Subreports = children.Values.ToArray(),
            ParameterDefinitions = parameterAuthoring.Definitions, CanCreateParameter = linkedParameterIds != null && parameterAuthoring.Reason == null,
            ParameterReadOnlyReason = parameterAuthoring.Reason,
            Pictures = part.Pictures.ToDictionary(p => p.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), p => p.Value),
            BasicConditions = nativeFormulas.GroupBy(f => f.Formula.Text).Where(g => g.All(f => f.Formula.Basic))
                .Select(g => g.Key).ToHashSet(StringComparer.Ordinal),
            Formulas = report.Fields.OfType<FormulaField>().GroupBy(f => f.Name.TrimStart('@'), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => (byName[g.Key].Count() > 1 ? StoredFormulaFields.Field(part, g.Key) : null) ?? byName[g.Key].FirstOrDefault(f => f.Formula.Text == g.First().FormulaText)?.Formula
                    ?? (byName[g.Key].Count() == 1 ? byName[g.Key].First().Formula : new ReportFormula(g.First().FormulaText, g.First().Syntax == FormulaSyntax.Basic) { DefaultValuesForNulls = g.First().DefaultValuesForNulls }), StringComparer.OrdinalIgnoreCase),
            Groups = groups, RecordSorts = sorts, RecordSortFields = part.RecordSortWriter?.Fields,
            Parameters = report.Fields.OfType<ParameterField>()
                .Select(p => new LayoutParameter(p.Name, p.DataType, p.DefaultValue, string.IsNullOrEmpty(p.PromptText) ? null : p.PromptText)).ToArray(),
            RunningTotals = describedTotals,
            RunningTotalOptions = runningTotalOptions,
            RunningTotalEntries = runningTotalEntries,
            RunningTotalDefinitions = nativeTotals,
            GroupSelectionFormula = groupSelection,
            Selections = new(recordSelection, groupSelection ?? ""),
            GroupLevels = report.Groups.Select(g => (g.TableName.Length == 0 || g.FieldName.StartsWith('@') ? g.FieldName : g.TableName + "." + g.FieldName, g.Condition,
                Majorsilence.Crystal.Converter.RdlConverter.GroupsByRun(report, g) && !report.Groups.Any(o => o.TopN != null || o.Condition != GroupCondition.EachValue || o.SortOrder == GroupSortOrder.Specified))).ToArray(),
            DatabaseFields = part.DatabaseFields.Sources,
            SubreportSelectionFields = part.Scope.Length == 0 || NativeSubreportSelection.Formula(part) == null ? null :
                NativeSubreportSelection.Fields(part).OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray(),
            // A range source is read for stored links, but no new link takes it.
            SubreportLinkFields = linkParameterTypes.Count == 0 && !canLinkNew ? null : linkSources.Values
                .Where(f => !f.Range && (linkParameterTypes.Contains(f.ParameterType) ||
                    canLinkNew && f.CreatesParameter))
                .OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray(),
            GroupFields = part.GroupInsertion?.Fields ?? [],
            GroupDateFields = part.GroupInsertion?.DateFields ?? [],
            GroupFieldIntervals = part.GroupInsertion?.FieldIntervals ?? new(),
            GroupSumFields = part.GroupInsertion?.SumFields ?? [],
            CrossTabFields = NativeCrossTabLayout.InsertFields(part, bands),
            SummarySources = part.SummaryPool?.Sources ?? [],
            SummaryFunctions = part.SummaryPool?.Functions ?? [],
            CanSummarizeReport = part.ReportSummaryFooter != null,
            Functions = ReportScripts.Functions(part),
            Scripts = scripts, CanCreateScript = ReportScripts.Pool(part) != null,
            ReportFields = part.ReportFields.Choices.Concat(part.DatabaseFields.Pictures).ToArray(),
            Inputs = inputs, FixedPrintClock = fixedPrintClock,
            RestoreFormulas = restoredFormulas ? model => StoredFormulaFields.Restore(model, part) : null,
            RestoreReferences = restored ? model => Majorsilence.Crystal.Parser.RptParser.RestoreReferences(model, part.Records) : null,
            ParentParameters = part.Scope.Length > 0 ? new(StringComparer.OrdinalIgnoreCase) : null,
            PrintDateAndTime = part.Scope.Length == 0 && header != null ? Core.PrintDateAndTime.From(fixedPrintClock) : null,
            Bindings = bands.SelectMany(s => s.Objects).Where(o => o.BindingType != null)
                .Select(o => new LayoutBinding(o.Binding!, o.BindingType!)).Distinct().ToArray() };
    }

    // The types a running total can print in that take a format: Int32, Number, Currency, Date, Time and DateTime.
    private static readonly byte[] RunningTotalTypes = [4, 6, 7, 9, 10, 15];
    // A print formats the machine's formats as English (United States), the language the
    // converted report prints in.
    private static readonly string MachineCurrency = System.Globalization.CultureInfo.GetCultureInfo("en-US").NumberFormat.CurrencySymbol;

    private static (IReadOnlyList<LayoutParameterDefinition> Definitions, string? Reason) ParameterAuthoring(
        ReportDefinitionPart part, HashSet<int> linked, ReportDefinition report)
    {
        try
        {
            var authoring = NativeParameterAuthoring.Read(part, linked, part.Scope.Length > 0);
            var definitions = authoring.Parameters.Select(authoring.Show).ToList();
            // The parser supplies missing print parameters from braced text. Show a dangling
            // formula reference as read-only, but never resurrect a name from a comment or literal.
            var declared = authoring.Parameters.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var field in report.Fields.OfType<ParameterField>().Where(f => !declared.Contains(f.Name)))
            {
                var uses = authoring.Uses(field.Name);
                if (!uses.Any(u => u.Formula)) continue;
                definitions.Add(new(new() { Name = field.Name, Type = field.DataType }, false, false, false)
                {
                    ReadOnlyReason = "This parameter has no definition in the report.",
                    Uses = uses.Select(u => u.Text).ToArray()
                });
            }
            return (definitions, authoring.Problem);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException or InvalidOperationException)
        {
            // Reading parameters for authoring never blocks opening the report.
            return ([], "RptStudio cannot read the parameter fields of this report.");
        }
    }

    private static string SectionName(Section section) => section.Type switch
        {
            SectionType.ReportHeader => "Report header", SectionType.PageHeader => "Page header",
            SectionType.GroupHeader => $"Group header {section.GroupLevel}", SectionType.GroupFooter => $"Group footer {section.GroupLevel}",
            SectionType.ReportFooter => "Report footer", SectionType.PageFooter => "Page footer", _ => section.Type.ToString()
        };

    private static LayoutObject Make(ReportDefinitionPart part, ControlRecord? c, string name, string kind, string text, ObjectBounds bounds, ObjectFormat f) =>
        new(c?.Name ?? name, c?.Kind ?? kind, c?.Caption?.Text ?? text, c?.Caption != null || c?.Label is { } run && run.Text == text,
            bounds, f.FontName, f.FontSize, f.Bold, f.Italic, f.Underline, f.ForeColor, f.BackColor, f.HAlign.ToString())
        {
            Id = c?.Id ?? "", CanRename = c?.ObjectName != null, FormatIndex = c?.FormatIndex, GridId = c?.GridId, Binding = c?.Reference, Font = c?.UniformFont, Endpoint = c?.Endpoint, DrawingStyle = c?.Drawing?.Original,
            LinkFormat = c?.LinkFormat, Look = ObjectLook.Read(part, c),
            CanEditParagraphs = c?.Caption != null,
            WholePointFont = c?.Fonts.Any(font => !font.HasTwips) == true,
            CanSetBounds = c is { HasWritableGeometry: true, GridId: null } && c.Kind != "Cross-tab",
            CanDelete = c is { GridId: null } && part.WritableSections.ContainsKey(c.Section) &&
                c.Start >= 0 && c.End > c.Start && c.End < part.Records.Count &&
                part.Records[c.End].Tag == part.Records[c.Start].Tag + 1
        };
}
