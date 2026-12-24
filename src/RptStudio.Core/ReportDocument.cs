using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using OpenMcdf;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace RptStudio.Core;

public sealed class DesignChanges
{
    public Dictionary<string, string> Labels { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Bindings { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, ObjectBounds> Bounds { get; init; } = new(StringComparer.Ordinal);
    /// <summary>The editor explicitly accepted new diagonal sizes in this batch. Never stored in the file.</summary>
    public bool AllowDiagonalLines { get; init; }
    public Dictionary<string, CrossTabOptions> Grids { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> GroupIntervals { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> GroupOrders { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RecordSortOrders { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, DrawingStyle> DrawingStyles { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, ReportFont> Fonts { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Replacement text for an object's stored Suppress condition, in its stored dialect.</summary>
    public Dictionary<string, string> SuppressFormulas { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Replacement text for a stored conditional font/color or section formula, keyed by rule ID.</summary>
    public Dictionary<string, string> FormatFormulas { get; init; } = new(StringComparer.Ordinal);
    internal Dictionary<string, IReadOnlyList<FormulaDependency>> ConditionDependencies { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, IReadOnlyList<FormulaDependency>> FormatDependencies { get; } = new(StringComparer.Ordinal);
}

/// <summary>An in-memory Crystal report. Each save starts from the original compound file.</summary>
public sealed partial class ReportDocument
{
    public const int MaxFileSize = 16 * 1024 * 1024;
    public const int MaxLabelLength = 2048;
    private readonly byte[] original;
    private readonly ReportDefinitionPart? rootPart;
    private readonly Dictionary<string, LayoutObject> controls;
    private readonly Dictionary<string, LayoutGroup> groups;
    private readonly Dictionary<string, LayoutRecordSort> recordSorts;
    public ReportLayout Layout { get; }

    /// <summary>Create an empty fixed-key schema-7 report with five writable sections.</summary>
    public static byte[] CreateBlank()
    {
        using var resource = typeof(ReportDocument).Assembly.GetManifestResourceStream("RptStudio.BlankReport.rpt")
            ?? throw new InvalidDataException("The blank report template is missing.");
        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);
        return bytes;
    }

    private ReportDocument(byte[] bytes, ReportDefinitionPart? part, ReportLayout layout)
    {
        original = bytes;
        rootPart = part;
        Layout = layout with { Revision = Convert.ToHexString(SHA256.HashData(bytes)), WriteVersion = NativeEdit.Version };
        var scopes = Layouts(Layout).ToArray();
        groups = scopes.SelectMany(l => l.Groups).ToDictionary(g => g.Id, StringComparer.Ordinal);
        recordSorts = scopes.SelectMany(l => l.RecordSorts?.Keys ?? []).Where(k => k.Id != null).ToDictionary(k => k.Id!, StringComparer.Ordinal);
        controls = scopes.SelectMany(l => l.Sections).SelectMany(s => s.Objects).Where(o => o.Id.Length > 0).ToDictionary(o => o.Id, StringComparer.Ordinal);
    }

    private static IEnumerable<ReportLayout> Layouts(ReportLayout layout) =>
        layout.Subreports.SelectMany(s => Layouts(s.Layout)).Prepend(layout);

    // Pending edits can add native paragraph or formula records before another target.
    // Placement order within the report survives these edits, while its record-index ID may change.
    internal string ResolveAfterDesignEdit(string id, ReportDocument edited)
    {
        if (ReferenceEquals(this, edited)) return id;
        if (string.IsNullOrEmpty(id) || !controls.TryGetValue(id, out var obj) || obj.FormatIndex is not int index)
            throw new ArgumentException("Choose a placement from the original report revision.");
        var (part, _) = edited.WritableScope(id[..id.LastIndexOf(':')]);
        return part.Controls[index].Id;
    }

    public FormulaPreview PreviewRow(string scope, string data, string? reportPath = null)
    {
        if (Layout.LegacyArchive != null) throw new ArgumentException("Row preview needs a decoded section layout.");
        var layout = FindLayout(scope);
        return FormulaEngine.Preview(layout, data, SavedAnswers(layout), reportPath);
    }

    private Dictionary<string, JsonElement>? SavedAnswers(ReportLayout layout)
    {
        if (layout.Inputs?.Prompts is not { Count: > 0 } prompts) return null;
        // A saved prompt can predate the link. It cannot identify the current parent.
        if (layout.ParentParameters != null)
            prompts = prompts.Where(pair => !layout.IsParentParameter(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return NativeParameterSelection.ReadForRow(original, prompts);
    }

    private ReportLayout FindLayout(string scope)
    {
        var layout = Layout;
        string path = "";
        foreach (var node in scope.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path += "/" + node;
            layout = layout.Subreports.SingleOrDefault(s => s.Id == path)?.Layout ?? throw new ArgumentException("Unknown subreport.");
        }
        return layout;
    }

    internal static ReportLayout OpenForPrint(ReadOnlySpan<byte> file) => Open(file, readDefinitions: false).Layout;

    public static ReportDocument Open(ReadOnlySpan<byte> file) => Open(file, readDefinitions: true);

    internal static void CheckFileSize(long length)
    {
        if (length > MaxFileSize) throw new InvalidDataException("Choose a report of 16 MiB or less.");
    }

    private static ReportDocument Open(ReadOnlySpan<byte> file, bool readDefinitions)
    {
        CheckFileSize(file.Length);
        if (!file.StartsWith(new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 }))
            throw new InvalidDataException("Choose a binary Crystal Reports .rpt file.");
        byte[] bytes = file.ToArray();
        using var design = new MemoryStream();
        ReportDefinitionPart part;
        SummaryInformation? summary;
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var source = RootStorage.Open(input);
            if (LegacyArchive.Read(source) is { } legacy)
                return new(bytes, null, new ReportLayout(0, []) { LegacyArchive = legacy });
            summary = SummaryInformation.Read(source);
            using var projection = RootStorage.Create(design, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen);
            int total = 0, count = 0, schemaBudget = ContentsCodec.MaxPayloadSize, pictureBudget = 32 * 1024 * 1024;
            part = ReportDefinitionPart.Read(source, projection, "", 0, bytes.Length, ref total, ref count, ref schemaBudget, ref pictureBudget, readDefinitions);
        }
        catch (Exception ex) when (ex is FileFormatException or IOException or ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new InvalidDataException("The report's compound file could not be read.", ex);
        }
        design.Position = 0;
        var parsed = RptParser.Parse(design);
        if (!parsed.Success || parsed.Report is null || parsed.Report.Sections.Count == 0)
            throw new InvalidDataException("No supported report sections could be read.");
        DefaultPageMargins.Apply(parsed);
        return new(bytes, part, ReportLayout.From(parsed.Report, part, readDefinitions) with { Summary = summary });
    }

    public CrossTabPreview PreviewCrossTab(string id, string data, int measure = 0) => PreviewCrossTab(id, data, (int?)measure);

    /// <summary>A null measure previews all stored summaries in their native arrangement.</summary>
    public CrossTabPreview PreviewCrossTab(string id, string data, int? measure)
    {
        if (!controls.TryGetValue(id, out var obj) || obj.CrossTab is not { } grid)
            throw new ArgumentException("Choose a cross-tab to preview.");
        var layout = FindLayout(id[..id.LastIndexOf(':')]);
        return CrossTabPreview.Build(grid, data, measure, layout, SavedAnswers(layout));
    }

    private static void ValidateControlName(ReportLayout layout, string name, LayoutObject? selected = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || !TextRecord.IsSupported(name) ||
            layout.Sections.SelectMany(s => s.Objects).Any(o => !ReferenceEquals(o, selected) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose a unique control name of up to 128 characters in this report.");
    }

    /// <summary>Insert one native object in a display-order section and return a new report revision.</summary>
    public byte[] InsertControl(NewControl request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (part, layout) = WritableScope(request.Scope);
        if ((uint)request.Section >= layout.Sections.Count ||
            !part.WritableSections.TryGetValue(layout.Sections[request.Section].FileIndex, out var section))
            throw new ArgumentException("Choose a writable report section.");
        ValidateControlName(layout, request.Name);
        if (request.EndSection != null || request.EndBottomTwips != null)
        {
            // One edit, so the editors undo the whole diagonal in one step.
            if (request is not { Kind: "Line", AllowDiagonalLines: true, Bounds: { Width: > 0, Height: 0 }, EndSection: int end, EndBottomTwips: int bottom } ||
                end <= request.Section)
                throw new ArgumentException(NativeShapeGeometry.LaterSectionOnly);
            var inserted = Open(InsertControl(request with { EndSection = null, EndBottomTwips = null }));
            string id = inserted.controls.Single(c => c.Key[..c.Key.LastIndexOf(':')] == request.Scope && c.Value.Name == request.Name).Key;
            return inserted.SetDrawingDestination(new(id, end, bottom) { AllowDiagonalLines = true });
        }
        if (request.Kind == "Subreport")
        {
            if (request.Scope.Length != 0 || request.Binding != null || request.BindingKind != null || request.Text != null || request.Image != null)
                throw new ArgumentException("Place a subreport in a main report section.");
            if (request.CreateSubreport && request.Report != null)
                throw new ArgumentException("Choose either a new blank subreport or an existing report.");
            var source = request.CreateSubreport ? CreateBlank() : request.Report;
            if (source is not { Length: > 0 }) throw new ArgumentException("Choose the report to insert.");
            var child = Open(source).rootPart ?? throw new ArgumentException("Import needs a supported native section layout.");
            var contents = NativeSubreport.Prepare(part, original, child, request);
            int slot = 0;
            var saved = WriteContents(part, storage =>
            {
                slot = NativeSubreport.FindSlot(part, storage);
                var design = section.InsertSubreport(part, request, slot);
                NativeSubreport.Store(storage, slot, source, contents);
                return design;
            });
            if (Open(saved).rootPart?.Children.ContainsKey(slot) != true)
                throw new InvalidDataException("The embedded report could not be reopened.");
            return saved;
        }
        if (request.Report != null || request.ReportName != null || request.CreateSubreport)
            throw new ArgumentException("Only a subreport placement takes a report source.");
        if (request.Kind is NativeOleObject.EmbeddedKind or NativeOleObject.LinkedKind)
            throw new ArgumentException(NativeOleObject.InsertRefusal(request.Kind));
        if (request.Kind == "Chart" && request.Image == null) return InsertChart(part, layout, section, request);
        if (request.Chart != null) throw new ArgumentException("Only a chart placement takes chart fields.");
        if (request.Kind == "Picture")
        {
            if (request.Binding != null || request.BindingKind != null || request.Text != null)
                throw new ArgumentException("A static picture takes an image and a placement.");
            var picture = NativePicture.FromImage(request.Image);
            var placement = request with { Bounds = picture.Fit(request.Bounds, layout.WidthTwips) };
            return WriteContents(part, storage =>
            {
                int ordinal = NativePicture.FindSlot(part, storage);
                var design = section.InsertPicture(part, placement, picture, ordinal);
                picture.Store(storage, ordinal);
                return design;
            });
        }
        if (request.Image != null) throw new ArgumentException("Only a picture placement takes an image.");
        if (request.Kind == "Field" && request.BindingKind == NativeDatabasePicture.FieldKind)
        {
            if (request.Text != null) throw new ArgumentException("A database picture takes a field and a placement.");
            var field = part.DatabaseFields.ResolvePicture(request.Binding);
            return WriteContents(part, storage => section.InsertDatabasePicture(part, request, field, NativeDatabasePicture.UnusedCache(part, storage)));
        }
        // Printing numbers records only beside the rows: in Details and the main report's group headers.
        string band = layout.Sections[request.Section].Name;
        // The field lookup ignores case, so check the field it found and not the requested spelling.
        string? special = request.BindingKind == "Special"
            ? part.ReportFields.Resolve(request.BindingKind, request.Binding).Field.Source : null;
        if (special == "Record Number" && band != "Details" &&
            !(request.Scope.Length == 0 && band.StartsWith("Group header ", StringComparison.Ordinal)))
            throw new ArgumentException("Place Record Number in a Details section or a main report group header.");
        // Only these sections belong to one group. The number of a page's or the report's group has no example.
        if (special == "Group Number" && !(band.StartsWith("Group ", StringComparison.Ordinal) || band == "Details" && layout.Groups.Count > 0))
            throw new ArgumentException("Place Group Number in a group header, a group footer or the Details section of a grouped report.");
        return WriteContents(part, section.Insert(part, request));
    }

    public byte[] InsertGroup(NewGroup request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (part, layout) = WritableScope(request.Scope);
        var insertion = part.GroupInsertion ?? throw new ArgumentException("This report does not support inserting a group.");
        return WriteContents(part, insertion.Write(part, layout, request));
    }

    public byte[] InsertGroupSummary(NewGroupSummary request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.GroupId) || !groups.TryGetValue(request.GroupId, out var group) || !request.WholeReport && !group.CanAddSummary)
            throw new ArgumentException("Choose a group with a writable footer and a native summary field pool.");
        var (part, layout) = WritableScope(request.GroupId[..request.GroupId.LastIndexOf(':')]);
        var target = !request.WholeReport ? part.SummaryTargets[group.Id] : part.ReportSummaryFooter is int footer ? (Level: -1, FooterSection: footer) :
            throw new ArgumentException("This report has no writable report footer for a total.");
        int? shareOf = null;
        if (request.PercentageOf is { } whole)
        {
            if (request.WholeReport) throw new ArgumentException("A report total is always 100 percent of itself. Add the percentage to a group.");
            if (whole == NewGroupSummary.Report) shareOf = 0;
            // The stored number is one more than the level. Only a group outside this one in the same report encloses it.
            else if (groups.TryGetValue(whole, out var outer) && layout.Groups.Any(g => g.Id == whole) && outer.Level < target.Level) shareOf = outer.Level + 1;
            else throw new ArgumentException("Choose the report or a group outside this one for the total that the percentage divides by.");
        }
        return WriteContents(part, part.SummaryPool!.Insert(part, layout, target, request, shareOf));
    }

    /// <summary>Delete one native object from a writable section and return a new report revision.</summary>
    public byte[] DeleteControl(string id)
    {
        if (string.IsNullOrEmpty(id) || rootPart == null || !controls.TryGetValue(id, out var obj) || !obj.CanDelete)
            throw new ArgumentException("Choose a control that RptStudio can delete from this report.");
        foreach (var part in rootPart.Parts())
        {
            var control = part.Controls.FirstOrDefault(c => c.Id == id);
            if (control == null) continue;
            if (!part.WritableSections.TryGetValue(control.Section, out var section))
                throw new ArgumentException("The selected control is not in a writable section.");
            int? removedChild = control.Subdocument is int child && part.Controls.Count(c => c.Subdocument == child) == 1 ? child : null;
            var design = section.Delete(part, control, removedChild);
            // The field list precedes the sections. A cross-tab that RptStudio wrote takes its own field entries with it.
            if (obj.CrossTab is { } grid && NativeCrossTabLayout.Read(part, part.Controls.IndexOf(control), grid) is { } written)
                return WriteContents(part, ContentsCodec.Encode(written.WithoutEntries(ContentsCodec.Decode(design),
                    ReportScripts.LinkedFormulaSlots(part, rootPart)), part.Envelope));
            if (control.Embedding is int slot)
            {
                bool erase = NativeOleErasure.IsSafe(part, slot, WriteCopy);
                return WriteContents(part, storage =>
                {
                    if (erase) NativeOleErasure.Overwrite(storage, slot);
                    else NativePicture.RemoveUnused(storage, part, slot);
                    return design;
                });
            }
            if (removedChild is int subSlot)
            {
                return WriteContents(part, storage =>
                {
                    string subName = FormattableString.Invariant($"Subdocument {subSlot}");
                    if (storage.ContainsEntry(subName)) storage.Delete(subName);
                    return design;
                });
            }
            if (control.Chart != null) return WriteContents(part, storage => RemoveChartTemplate(storage, part, control, design));
            return WriteContents(part, design);
        }
        throw new ArgumentException("The selected control could not be found.");
    }

    public byte[] SetPrintDateAndTime(PrintDateAndTime setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        var (part, _) = WritableScope("");
        var header = NativeSubreportDirectory.Read(part.Records.FirstOrDefault())
            ?? throw new ArgumentException("This report has no editable print date and time.");
        var value = setting.NativeValue();
        if (value == header.FixedPrintClock) return (byte[])original.Clone();
        var payload = header.SetPrintClock(part.Payload, value);
        return WriteContents(part, ContentsCodec.Encode(payload, part.Envelope));
    }

    public byte[] SetScript(ScriptChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (part, layout) = WritableScope(change.Scope);
        // A text control can normalize line endings without editing the formula.
        // Keep the original body and dependency records, including references
        // that the editor cannot compile. CheckScript still validates explicitly.
        if (change.Ordinal is int ordinal && layout.Scripts.FirstOrDefault(s => s.Ordinal == ordinal) is { } stored &&
            change.Name == stored.Name && change.Syntax == stored.Syntax && change.ResultType == stored.ResultType &&
            (change.DefaultValuesForNulls == null || change.DefaultValuesForNulls == stored.DefaultValuesForNulls) &&
            (change.Text == stored.Text || NativeFormula.NormalizeLineBreaks(change.Text) == NativeFormula.NormalizeLineBreaks(stored.Text)))
            return (byte[])original.Clone();
        return WriteContents(part, ReportScripts.Write(part, change, root: rootPart));
    }

    public string CheckScript(ScriptChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (part, _) = WritableScope(change.Scope);
        return ReportScripts.Prepare(part, change, root: rootPart).ChangesOnlyNullTreatment ? "Null treatment checked." : "Formula checked.";
    }

    public byte[] SetDatabasePictureField(DatabasePictureBinding change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (part, _) = WritableScope(change.Scope);
        var control = part.Controls.FirstOrDefault(c => c.DatabasePictureIndex == change.PictureIndex);
        if (control?.DatabasePicture is not { } picture || !part.DatabaseFields.IsDeclaredPicture(picture))
            throw new ArgumentException("Choose a database picture with a verified field in this report.");
        var field = part.DatabaseFields.ResolvePicture(change.Source);
        if (field.Slot == picture.Slot) return (byte[])original.Clone();
        return WriteContents(part, storage => NativeDatabasePicture.Rebind(part, control, field, NativeDatabasePicture.UnusedCache(part, storage)));
    }

    internal byte[] SetSubreportLinks(IReadOnlyList<SubreportLinkChange> changes)
    {
        // Adding and removing link records can renumber later placements. Resolve each
        // original target by its stable placement index in the current in-memory copy.
        var current = this;
        byte[] bytes = original;
        // Crystal parameter names ignore case, so the keys hold them in one case.
        var edited = new HashSet<(string Id, string? Parameter)>();
        var selections = new Dictionary<(string Child, string? Parameter), string?>();
        foreach (var change in changes)
        {
            if (change == null || string.IsNullOrEmpty(change.Id) ||
                !controls.TryGetValue(change.Id, out var originalControl) || originalControl.SubreportId == null ||
                originalControl.FormatIndex is not int index || !edited.Add((change.Id, change.Parameter?.ToUpperInvariant())))
                throw new ArgumentException("Choose each subreport link once on its original placement.");
            if (change.SelectData is bool enabled)
            {
                var key = (originalControl.SubreportId, change.Parameter?.ToUpperInvariant());
                string? field = enabled ? change.SelectionField : null;
                if (selections.TryGetValue(key, out var earlier) && !string.Equals(earlier, field, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose one selection field for each parameter in a shared subreport.");
                selections[key] = field;
            }
            string scope = change.Id[..change.Id.LastIndexOf(':')];
            var (part, _) = current.WritableScope(scope);
            bytes = current.ApplySubreportLink(change with { Id = part.Controls[index].Id });
            if (edited.Count < changes.Count) current = Open(bytes);
        }
        if (changes.Count == 0) return (byte[])original.Clone();
        return SettleSharedSelections(changes, bytes);
    }

    public byte[] SetSubreportLink(SubreportLinkChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return SettleSharedSelections([change], ApplySubreportLink(change));
    }

    private byte[] ApplySubreportLink(SubreportLinkChange change)
    {
        if (change.SelectData.HasValue) return SetLinkSelection(change);
        if (change.SelectionField != null) throw new ArgumentException("Choose whether to select data using the child field.");
        if (string.IsNullOrEmpty(change.Id) || !controls.TryGetValue(change.Id, out var obj) || obj.LinkTable is not { } table)
            throw new ArgumentException("Choose a placement with editable subreport links.");
        var (part, layout) = WritableScope(change.Id[..change.Id.LastIndexOf(':')]);
        var field = layout.SubreportLinkFields?.SingleOrDefault(f => string.Equals(f.Source, change.Source, StringComparison.OrdinalIgnoreCase));
        if (change.Action == "Create") return LinkNewParameter(change, obj, part, table, field);
        if (change.Action == "Add")
        {
            var target = table.Available.SingleOrDefault(p => p.Parameter.Equals(change.Parameter, StringComparison.OrdinalIgnoreCase));
            if (target == null || field?.ParameterType != target.Type)
                throw new ArgumentException("Choose an unlinked child parameter and a compatible parent source. " +
                    "A link feeds one discrete value, so a parameter that takes a range or several values cannot be linked.");
            return WriteContents(part, NativeSubreportLink.Add(part, table, target, field));
        }
        var link = table.Existing.SingleOrDefault(l => l.Parameter.Equals(change.Parameter, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Choose an existing editable subreport link on this placement.");
        if (change.Action == "Remove" && change.Source == null && link.CanRemove)
        {
            if (link.SelectData == true && !layout.Sections.SelectMany(s => s.Objects).Any(o => o.Id != obj.Id &&
                o.SubreportId == obj.SubreportId && o.SubreportLinks?.Any(l => l.Parameter == link.Parameter && l.SelectData == true) == true))
            {
                var cleared = SetLinkSelection(change with { Action = "Change", Source = link.Source, SelectData = false });
                return Open(cleared).ApplySubreportLink(change);
            }
            return WriteContents(part, NativeSubreportLink.Remove(part, table, link));
        }
        if (change.Action != "Change") throw new ArgumentException("Choose an available action for this subreport link.");
        // Keeping the source needs no lookup: a stored link can have one that no new link takes.
        if (string.Equals(change.Source, link.Source, StringComparison.OrdinalIgnoreCase)) return (byte[])original.Clone();
        if (field?.Type != link.Type)
            throw new ArgumentException("Choose a declared parent source of the same type as the current source.");
        return WriteContents(part, NativeSubreportLink.Replace(part, link, field));
    }

    public byte[] SetDrawingDestination(DrawingDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var obj = string.IsNullOrEmpty(destination.Id) ? null : controls.GetValueOrDefault(destination.Id);
        if (obj is not { Kind: "Line" or "Box" })
            throw new ArgumentException(NoEditableEnd);
        var (part, layout) = WritableScope(destination.Id[..destination.Id.LastIndexOf(':')]);
        var control = part.Controls.SingleOrDefault(c => c.Id == destination.Id);
        if (control?.Shape is not { } stored) throw new ArgumentException(NoEditableEnd);
        int first = layout.Sections.Select(s => s.FileIndex).ToList().IndexOf(control.Section);
        if (first < 0 || destination.Section < first || destination.Section >= layout.Sections.Count ||
            destination.Section > short.MaxValue || destination.BottomTwips < 0)
            throw new ArgumentException("Choose the starting section or a later section and a nonnegative offset in twips.");
        if (stored.Section == destination.Section && stored.Bottom == destination.BottomTwips)
            return (byte[])original.Clone();
        if (obj is { Kind: "Line", Bounds.Width: not 0 })
        {
            // The only end such a line can take is written as a bounds edit, so a line whose bounds cannot
            // change has no end to edit (review of 676fdb5, R-5).
            if (!obj.CanSetBounds) throw new ArgumentException(NoEditableEnd);
            // RAS moves the end of a line with a width back to its own section, level with its top, and
            // SP40 then prints it there as a horizontal line. RAS does so for a stored diagonal as well
            // (review of 676fdb5, R-1: DiagV Bottom 40 gives W800 H0). Any other end would make it diagonal.
            if (destination.Section == first && destination.BottomTwips == obj.Bounds.Top)
                return WriteContents(part, control.SetHorizontalEnd(part, first, obj.Bounds));
            // Extended mode: SAP's own form of a line from one section into a later one (R-042 V7a, V7e).
            if (destination.AllowDiagonalLines && destination.Section > first)
            {
                // RptStudio prints this form only from a main report group header of one section to the footer
                // of the same group, which is also the only place SP40 printed it (R-042 V7a, V7e). From a header
                // of several sections it prints only upright lines and boxes into the footer.
                string start = layout.Sections[first].Name, end = layout.Sections[destination.Section].Name;
                if (destination.Id[..destination.Id.LastIndexOf(':')].Length != 0 ||
                    !start.StartsWith("Group header ", StringComparison.Ordinal) ||
                    layout.Sections.Count(s => s.Name == start) != 1 ||
                    end != "Group footer " + start["Group header ".Length..] ||
                    layout.Sections.Count(s => s.Name == end) != 1)
                    throw new ArgumentException(NativeShapeGeometry.LaterSectionOnly);
                if (!obj.CanDrawDiagonal || obj.Bounds.Width < 0 || obj.DrawingStyle == null) throw new ArgumentException(NativeShapeGeometry.CannotResize);
                return WriteContents(part, control.SetSpanningDiagonal(part, destination, obj.Bounds, obj.DrawingStyle.ForDiagonal()));
            }
            // A line read with a height can take an end below its top once its width is 0. An end in its own
            // section above its top, or more than 65,535 twips below it, stays refused then, so it gets that
            // refusal at once, as on main (review of 4b0d128, ED-1).
            if (destination.Section == first && ReadWithHeight(obj) &&
                (uint)(destination.BottomTwips - obj.Bounds.Top) > ushort.MaxValue)
                throw new ArgumentException(ControlRecord.EndBelowTop);
            throw new ArgumentException(NativeShapeGeometry.StraightLinesOnly + LineEndFix(obj));
        }
        if (!obj.CanSetDestination) throw new ArgumentException(NoEditableEnd);
        return WriteContents(part, control.SetDestination(part, first, destination, layout.Sections[first].HeightTwips));
    }

    private const string NoEditableEnd = "Choose a drawing with an editable section endpoint.";
    private const string HorizontalEnd = " A horizontal line ends in its own section, level with its start.";

    // The edit that makes another end possible for a line with a width. A line that ends in another
    // section moves its end back level with its start first, whatever its kind word; the bounds refusal,
    // which the editors repeat without the word, names the same edit (review of 676fdb5, R-4: main's
    // word-1 line with a height that ends in a later section). SP40 reads a line with word 0 that ends in
    // its own section from its width and its end, so such a line with a height becomes vertical first
    // (review of f71025b, R141-REF-03). A word-1 line that ends in its own section reads with no height.
    private static string LineEndFix(LayoutObject line) =>
        ReadWithHeight(line) ? " Give the line a width of 0 before you move its end." : HorizontalEnd;

    // A line that ends in its own section and is read with a height (and, here, a width).
    private static bool ReadWithHeight(LayoutObject line) => !line.VerticalBoundsReadOnly && line.Bounds.Height != 0;

    private (ReportDefinitionPart Part, ReportLayout Layout) WritableScope(string scope)
    {
        var part = rootPart ?? throw new ArgumentException("This legacy archive has no writable sections.");
        var layout = FindLayout(scope ?? throw new ArgumentException("Missing report scope."));
        foreach (string segment in scope.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                !part.Children.TryGetValue(index, out var child)) throw new ArgumentException("Unknown subreport.");
            part = child;
        }
        if (scope != part.Scope) throw new ArgumentException("Unknown subreport.");
        return (part, layout);
    }

    private byte[] WriteContents(ReportDefinitionPart part, byte[] bytes) => WriteContents(part, _ => bytes);

    private byte[] WriteContents(ReportDefinitionPart part, Func<Storage, byte[]> edit) =>
        WriteCopy(root => ReplaceContents(root, part, edit));

    private static void ReplaceContents(Storage storage, ReportDefinitionPart part, Func<Storage, byte[]> edit)
    {
        foreach (string segment in part.Scope.Split('/', StringSplitOptions.RemoveEmptyEntries))
            storage = storage.OpenStorage("Subdocument " + segment);
        byte[] bytes = edit(storage);
        using var target = storage.OpenStream("Contents");
        target.SetLength(bytes.Length);
        target.Position = 0;
        target.Write(bytes);
    }

    /// <summary>Edit a uniquely named static caption in the main report.</summary>
    public byte[] SaveCopy(IReadOnlyDictionary<string, string> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var names = Layout.Sections.SelectMany(s => s.Objects).Where(o => o.Name.Length > 0).ToLookup(o => o.Name, StringComparer.Ordinal);
        var changes = new DesignChanges();
        foreach (var (name, value) in edits)
        {
            var matches = names[name].ToArray();
            if (matches.Length != 1 || !matches[0].Editable || matches[0].Kind is not ("Text" or "Field heading"))
                throw new ArgumentException($"'{name}' is not an editable static label.");
            changes.Labels.Add(matches[0].Id, value);
        }
        return SaveDesign(changes);
    }

    /// <summary>Apply edits using the scoped IDs from the design view, including embedded documents.</summary>
    public byte[] SaveDesign(DesignChanges changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Bindings is null || changes.Labels is null || changes.Bounds is null || changes.Grids is null || changes.Fonts is null || changes.DrawingStyles is null || changes.GroupOrders is null || changes.GroupIntervals is null || changes.RecordSortOrders is null || changes.SuppressFormulas is null || changes.FormatFormulas is null) throw new ArgumentException("Missing edit collection.");
        var edits = new DesignChanges();
        foreach (var (id, text) in changes.Labels)
        {
            if (!controls.TryGetValue(id, out var obj) || !obj.Editable) throw new ArgumentException("The selected text is not editable.");
            string value;
            if (obj.Kind is "Text" or "Field heading") value = PlainCaption.Normalize(text);
            else if (text != null && TextRecord.IsSupported(text)) value = text;
            else throw new ArgumentException($"Use one line of up to {MaxLabelLength} BMP characters for the title.");
            if (value != obj.Text) edits.Labels.Add(id, value);
        }
        foreach (var (id, source) in changes.Bindings)
        {
            if (source is null || !controls.TryGetValue(id, out var obj) || obj.BindingType == null)
                throw new ArgumentException("Choose a database field that supports rebinding.");
            if (source == obj.Binding) continue;
            string scope = id[..id.LastIndexOf(':')];
            if (!controls.Values.Any(o => o.Binding == source && o.BindingType == obj.BindingType &&
                o.Id[..o.Id.LastIndexOf(':')] == scope))
                throw new ArgumentException("Choose a field of the same type in this report.");
            edits.Bindings[id] = source;
        }
        var diagonalSizes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, bounds) in changes.Bounds)
        {
            if (bounds is null || !controls.TryGetValue(id, out var obj) || !obj.CanSetBounds) throw new ArgumentException("This control manages its own layout.");
            if (obj.VerticalBoundsReadOnly && (bounds.Top != obj.Bounds.Top || bounds.Height != obj.Bounds.Height))
                throw new ArgumentException("A shape spanning sections has a separate endpoint. Only its horizontal bounds can be changed.");
            // A line that a file already stores with both a width and a height can still move. A vertical
            // line that ends in another section keeps its width of 0. One with a width moves its end back
            // level with its start before its size changes, as an end move of that line names (LineEndFix;
            // review of 676fdb5, R-4); a width of 0 would leave such a line of no height with no size.
            if (obj.Kind == "Line" && NativeShapeGeometry.Diagonal(bounds.Width, bounds.Height, obj.VerticalBoundsReadOnly) &&
                (bounds.Width != obj.Bounds.Width || bounds.Height != obj.Bounds.Height))
            {
                if (obj.VerticalBoundsReadOnly)
                    throw new ArgumentException(NativeShapeGeometry.StraightLinesOnly + (obj.Bounds.Width != 0
                        ? HorizontalEnd : " A line that ends in another section must have a width of 0."));
                if (!changes.AllowDiagonalLines)
                    throw new ArgumentException(NativeShapeGeometry.StraightLinesOnly + " Give the line a width of 0 or a height of 0.");
                if (bounds.Width < 0 || bounds.Height < 0) throw new ArgumentException(NativeShapeGeometry.DownwardOnly);
                if (!obj.CanDrawDiagonal) throw new ArgumentException(NativeShapeGeometry.CannotResize);
                diagonalSizes.Add(id);
            }
            if (bounds != obj.Bounds) edits.Bounds.Add(id, bounds);
        }
        foreach (var (id, grid) in changes.Grids)
        {
            if (grid is null || !controls.TryGetValue(id, out var obj) || obj.CrossTab is not { CanEditOptions: true }) throw new ArgumentException("Choose a supported cross-tab.");
            if (grid != obj.CrossTab.Options) edits.Grids.Add(id, grid);
        }
        foreach (var (id, order) in changes.GroupOrders)
        {
            if (!groups.TryGetValue(id, out var group) || !group.CanEditOrder)
                throw new ArgumentException("Choose a report group with an editable sort order.");
            if (order is not ("Ascending" or "Descending")) throw new ArgumentException("Choose ascending or descending group order.");
            if (order != group.Order) edits.GroupOrders.Add(id, order);
        }
        foreach (var (id, interval) in changes.GroupIntervals)
        {
            if (!groups.TryGetValue(id, out var group) || !group.CanEditInterval)
                throw new ArgumentException("Choose a date, time or date-time group with an editable interval.");
            if (group.Intervals?.Contains(interval) != true) throw new ArgumentException("Choose an interval that this group's field supports.");
            if (interval != group.Interval) edits.GroupIntervals.Add(id, interval);
        }
        foreach (var (id, direction) in changes.RecordSortOrders)
        {
            if (!recordSorts.TryGetValue(id, out var sort) || !sort.CanEditDirection)
                throw new ArgumentException("Choose a database record sort with an editable direction.");
            if (direction is not ("Ascending" or "Descending")) throw new ArgumentException("Choose ascending or descending sort direction.");
            if (direction != sort.Direction) edits.RecordSortOrders.Add(id, direction);
        }
        foreach (var (id, font) in changes.Fonts)
        {
            if (font is null || !controls.TryGetValue(id, out var obj) || obj.Font == null) throw new ArgumentException("Choose a control with a uniform native font.");
            font.Validate();
            if (font != obj.Font) edits.Fonts.Add(id, font);
        }
        foreach (var (id, style) in changes.DrawingStyles)
        {
            if (style == null || !controls.TryGetValue(id, out var obj) || obj.DrawingStyle == null)
                throw new ArgumentException("Choose a line or box with editable native border settings.");
            var normalized = style.Validate(obj.Kind == "Box");
            if (normalized != obj.DrawingStyle) edits.DrawingStyles.Add(id, normalized);
        }
        // Check the combined change. A dashed horizontal line can become diagonal without an
        // explicit style edit. Moving a legacy diagonal alone must preserve its stored border.
        foreach (string id in diagonalSizes.Union(edits.DrawingStyles.Keys).ToArray())
        {
            var obj = controls[id];
            var size = edits.Bounds.GetValueOrDefault(id, obj.Bounds);
            if (!diagonalSizes.Contains(id) && !(obj.IsDiagonal &&
                NativeShapeGeometry.Diagonal(size.Width, size.Height, obj.VerticalBoundsReadOnly))) continue;
            var style = edits.DrawingStyles.GetValueOrDefault(id, obj.DrawingStyle!).ForDiagonal();
            if (style != obj.DrawingStyle) edits.DrawingStyles[id] = style;
            else edits.DrawingStyles.Remove(id);
        }
        foreach (var (id, formula) in changes.SuppressFormulas)
        {
            var (text, dependencies) = CheckSuppress(id, formula);
            if (dependencies != null)
            {
                edits.ConditionDependencies[id] = dependencies;
                edits.SuppressFormulas[id] = text;
            }
        }
        foreach (var (id, formula) in changes.FormatFormulas)
        {
            var (text, dependencies) = CheckFormat(id, formula);
            if (dependencies != null)
            {
                edits.FormatDependencies[id] = dependencies;
                edits.FormatFormulas[id] = text;
            }
        }
        if (edits.Bindings.Count == 0 && edits.Labels.Count == 0 && edits.Bounds.Count == 0 && edits.Grids.Count == 0 && edits.Fonts.Count == 0 && edits.DrawingStyles.Count == 0 && edits.GroupOrders.Count == 0 && edits.GroupIntervals.Count == 0 && edits.RecordSortOrders.Count == 0 && edits.SuppressFormulas.Count == 0 && edits.FormatFormulas.Count == 0) return (byte[])original.Clone();
        if (rootPart == null) throw new ArgumentException("This report's legacy archive is read-only.");
        return WriteCopy(root => rootPart.StoreChanges(root, edits));
    }

    /// <summary>Validate a replacement Suppress condition in its stored dialect without writing the report.</summary>
    public string ValidateSuppressFormula(string id, string formula) => CheckSuppress(id, formula).Text;

    /// <summary>Validate a replacement conditional font/color or section formula in its stored dialect.</summary>
    public string ValidateFormatFormula(string id, string formula) => CheckFormat(id, formula).Text;

    private (string Text, IReadOnlyList<FormulaDependency>? Dependencies) CheckSuppress(string id, string? formula)
    {
        if (formula is null || !controls.TryGetValue(id, out var obj) || obj.SuppressSyntax == null || rootPart == null ||
            rootPart.Parts().SelectMany(p => p.Conditions.Select(c => (Part: p, Control: c.Key, Formula: c.Value)))
                .FirstOrDefault(c => c.Control.Id == id) is not { Part: { } part } condition)
            throw new ArgumentException("Choose an object with a stored Suppress formula that RptStudio can edit.");
        string text = NativeFormula.NormalizeLineBreaks(formula);
        return text == condition.Formula.Text ? (text, null) : (text, condition.Formula.Revise(text, part.Formulas));
    }

    private (string Text, IReadOnlyList<FormulaDependency>? Dependencies) CheckFormat(string id, string? formula)
    {
        if (formula is null || rootPart == null ||
            rootPart.Parts().SelectMany(p => p.AllFormatRules().Select(r => (Part: p, Rule: r)))
                .FirstOrDefault(r => r.Rule.Id == id) is not { Part: { } part, Rule: { } rule })
            throw new ArgumentException("Choose a stored conditional formatting rule that RptStudio can edit.");
        string text = NativeFormula.NormalizeLineBreaks(formula);
        return text == rule.Formula.Text ? (text, null) : (text, rule.Formula.Revise(text, part.Formulas));
    }

    private byte[] WriteCopy(Action<RootStorage> apply)
    {
        using var output = new MemoryStream();
        output.Write(original);
        output.Position = 0;
        using (var root = RootStorage.Open(output, StorageModeFlags.LeaveOpen))
        {
            if (rootPart?.HasSubreportRepair == true)
            {
                using var contents = root.OpenStream("Contents");
                contents.SetLength(0);
                contents.Write(rootPart.Envelope);
            }
            apply(root);
        }
        if (output.Length > MaxFileSize) throw new InvalidDataException("The edited report exceeds the 16 MiB file limit.");
        return output.ToArray();
    }
}
