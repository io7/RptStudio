using System.Collections.Generic;
using System.ComponentModel.Design;
using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace RptStudio.VisualStudio;

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed partial class ReportPane : WindowPane, IVsPersistDocData, IPersistFileFormat
{
    private readonly IServiceProvider site;
    private readonly TemplateView surface;
    private string moniker = "";
    // The file that the report was opened from or last saved as, for its File Path and Name field.
    private string? ReportPath => moniker.Length == 0 ? null : moniker;
    private string sourcePath = "";
    // Undo closures keep the deterministic design revision. The committed bytes also
    // contain the clocks from the last successful disk write.
    private byte[] original = Array.Empty<byte>();
    private byte[] committed = Array.Empty<byte>();
    // A new child belongs to the structural Undo revision that created it.
    private readonly ConditionalWeakTable<byte[], TemplateNewClock[]> newChildClocks = new();
    private TemplateNewClock[] savedNewClocks = Array.Empty<TemplateNewClock>();
    // Structural edits change record ordinals. Subsequent edits address the inspected working revision.
    private byte[]? staged;
    private byte[] Working => staged ?? original;
    private bool HasChanges => surface.IsDirty || staged != null;
    private uint cookie;
    private bool busy;
    private bool openedReadOnly;

    internal ReportPane(IServiceProvider site) : base(site)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        this.site = site;
        Content = surface = new TemplateView(QueryEdit, NotifyDirty, CaptureRevision, PreviewGridAsync, PreviewRowAsync, CheckSuppressAsync, CheckFormatAsync,
            InsertControl, InsertGroup, InsertCrossTab, InsertGroupSummary, DeleteControl, SetDrawingDestination, SetSubreportLinks, SetPictureBinding, s => EngineClient.CheckScriptAsync(Working, s), SetScript, InspectFormatAsync, CheckObjectFormatAsync, SetObjectFormat, InspectTextAsync, SetTextContent, SetPrintDateAndTime, SetParameter, InsertRunningTotal, SetRunningTotal, SetGroupOrder, SetRecordSort, PrintAsync, () => moniker);
        surface.BindCompatibility(site);
        surface.HistoryStepped += SettleHistoryStep;
    }

    // Undo and Redo can combine a staged structural revision with pending edits (captions, styles,
    // group settings) that together write the saved file, also when a Save ran between the steps.
    // Then the saved file is the working state again and the document is clean. Each history step
    // that leaves both a staged revision and pending edits is checked once against the disk bytes.
    private void SettleHistoryStep()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (staged is not { } bytes || !surface.IsDirty || PendingClocks(bytes).Any()) return;
        var pending = surface.Changes();
        var saved = original;
        bool focused = surface.IsKeyboardFocusWithin;
        bool adopted = false;
        // A failed comparison leaves the document dirty, which is safe; the step itself has succeeded.
        RunOperation(() =>
        {
            if (!ThreadHelper.JoinableTaskFactory.Run(() => EngineClient.SaveAsync(bytes, pending)).SequenceEqual(saved)) return;
            var layout = ThreadHelper.JoinableTaskFactory.Run(() => EngineClient.InspectAsync(saved));
            staged = null;
            // Selection follows the placement, since the saved revision can number records differently.
            surface.ShowLayout(layout, false, preserveSelection: true);
            adopted = true;
        });
        if (adopted && focused) surface.FocusOutline();
    }

    protected override void Initialize()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        base.Initialize();
        InitializePropertyBrowser();
        if (GetService(typeof(IMenuCommandService)) is not IMenuCommandService commands) return;
        AddHistoryCommand(VSConstants.VSStd97CmdID.Undo, false);
        AddHistoryCommand(VSConstants.VSStd97CmdID.Redo, true);

        void AddHistoryCommand(VSConstants.VSStd97CmdID id, bool redo)
        {
            var command = new OleMenuCommand((_, _) => surface.StepGroupEdit(redo),
                new CommandID(VSConstants.GUID_VSStandardCommandSet97, (int)id));
            command.BeforeQueryStatus += (_, _) => command.Supported = command.Enabled = surface.CanStepGroupEdit(redo);
            commands.AddCommand(command);
        }
    }

    private async Task<byte[]> PreviewBytesAsync()
    {
        var edits = surface.Changes();
        var design = original;
        var file = committed;
        var revision = Working;
        var clocks = PendingClocks(revision).ToArray();
        var bytes = edits.Count == 0 ? revision : await EngineClient.SaveAsync(revision, edits).ConfigureAwait(false);
        return await SaveClocksAsync(bytes, design, file, false, clocks).ConfigureAwait(false);
    }

    private TemplateNewClock[] ClocksFor(byte[] revision) =>
        newChildClocks.TryGetValue(revision, out var clocks) ? clocks : Array.Empty<TemplateNewClock>();

    private IEnumerable<TemplateNewClock> PendingClocks(byte[] revision) => ClocksFor(revision).Except(savedNewClocks);

    private void CarryClocks(byte[] previous, byte[] revision, TemplateLayout layout, TemplateNewClock? added = null)
    {
        var existing = ClocksFor(previous);
        if (existing.Length == 0 && added == null) return;
        var clocks = existing.Where(c => c.Scope != added?.Scope && layout.Subreports.Any(s => s.Id == c.Scope)).ToList();
        if (added != null) clocks.Add(added);
        if (clocks.Count > 0) newChildClocks.GetValue(revision, _ => clocks.ToArray());
    }

    private static Task<byte[]> SaveClocksAsync(byte[] bytes, byte[] design, byte[] file, bool save, TemplateNewClock[] clocks)
    {
        if (clocks.Length == 0 && (ReferenceEquals(bytes, design) || bytes.SequenceEqual(design))) return Task.FromResult(file);
        if (!save && ReferenceEquals(file, design) && clocks.Length == 0) return Task.FromResult(bytes);
        return EngineClient.ApplySaveClocksAsync(bytes, file, save, clocks);
    }

    private async Task<PreviewTable> PreviewGridAsync(TemplateObject grid, string json, int? measure) =>
        await EngineClient.PreviewAsync(await PreviewBytesAsync().ConfigureAwait(false), grid, json, measure).ConfigureAwait(false);

    private async Task<TemplateRow> PreviewRowAsync(string scope, string json) =>
        await EngineClient.PreviewRowAsync(await PreviewBytesAsync().ConfigureAwait(false), scope, json, ReportPath).ConfigureAwait(false);

    private Task<string> CheckSuppressAsync(string id, string formula) =>
        EngineClient.CheckSuppressAsync(Working, id, formula);

    private Task<string> CheckFormatAsync(string id, string formula) =>
        EngineClient.CheckFormatAsync(Working, id, formula);

    private async Task<PrintSnapshot> PrintAsync(string json, Dictionary<string, PrintInterval[]> ranges, string? sqlitePath, bool useSavedRows,
        SqlServerSelection? sqlServer,
        System.Threading.CancellationToken token)
    {
        var bytes = await PreviewBytesAsync().ConfigureAwait(false);
        var result = await EngineClient.PrintAsync(bytes, json, ranges, sqlitePath, useSavedRows, sqlServer, ReportPath, token).ConfigureAwait(false);
        result.Source = bytes;
        return result;
    }

    private bool QueryEdit()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (busy || openedReadOnly) return false;
        if (staged != null) return true;
        if (site.GetService(typeof(SVsQueryEditQuerySave)) is not IVsQueryEditQuerySave2 query) return false;
        // Checkout can reload the designer, replacing its objects and clearing
        // history. The command that requested checkout belongs to the old view.
        var pending = surface.Changes();
        int hr = query.QueryEditFiles(0, 1, new[] { moniker }, null, null, out uint decision, out _);
        return ErrorHandler.Succeeded(hr) && decision == (uint)tagVSQueryEditResult.QER_EditOK &&
            ReferenceEquals(pending, surface.Changes());
    }

    private void NotifyDirty(bool dirty)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (cookie == 0) return;
        dirty |= staged != null;
        if (site.GetService(typeof(SVsRunningDocumentTable)) is IVsRunningDocumentTable table)
            table.NotifyDocumentChanged(cookie, (uint)(dirty ? __VSRDTATTRIB.RDTA_DocDataIsDirty : __VSRDTATTRIB.RDTA_DocDataIsNotDirty));
    }

    private int RunOperation(Action operation, Action<string>? reportError = null)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (busy) return VSConstants.E_PENDING;
        busy = true;
        surface.IsEnabled = false;
        try { operation(); return VSConstants.S_OK; }
        catch (Exception ex) { reportError?.Invoke(ex.Message); return Marshal.GetHRForException(ex); }
        finally { busy = false; surface.IsEnabled = true; }
    }

    private void InsertControl(TemplateInsertion insertion)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // The insertion is applied on top of the pending edits, so an open caption edit goes in first.
        surface.CommitTextEdit();
        bool subreport = insertion.Kind == "Subreport" && !insertion.CreateSubreport;
        if (insertion.Kind == "Picture" || subreport)
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = subreport ? "Insert subreport" : "Insert picture",
                Filter = subreport ? "Crystal reports (*.rpt)|*.rpt" : "Pictures (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp"
            };
            if (picker.ShowDialog() != true) return;
            try
            {
                using var stream = new FileStream(picker.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
                int limit = subreport ? 16 : 4;
                long size = stream.Length;
                if (size < 1 || size > limit * 1024 * 1024)
                    throw new IOException(subreport ? "Choose a report of 16 MiB or less." : "Choose a picture of 4 MiB or less.");
                using var reader = new BinaryReader(stream);
                var bytes = reader.ReadBytes((int)size);
                if (bytes.Length != size) throw new EndOfStreamException("The selected file changed while it was being opened.");
                string data = Convert.ToBase64String(bytes);
                if (subreport)
                {
                    insertion.Report = data;
                    insertion.ReportName = Path.GetFileName(picker.FileName);
                }
                else insertion.Image = data;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                surface.ShowError(error.Message);
                return;
            }
        }
        if (!QueryEdit()) return;
        int result = RunOperation(() =>
        {
            var revision = Working;
            var beforeLayout = surface.RootLayout;
            var beforeSelection = surface.Selection;
            var edits = surface.Changes();
            var inserted = ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                var bytes = await EngineClient.SaveAsync(revision, edits, insertion).ConfigureAwait(false);
                var layout = await EngineClient.InspectAsync(bytes).ConfigureAwait(false);
                var added = insertion.Kind == "Subreport" ? layout.Subreports.FirstOrDefault(s => !beforeLayout.Subreports.Any(old => old.Id == s.Id)) : null;
                var clock = added == null ? null : await EngineClient.CaptureNewClockAsync(bytes, added.Id, insertion.CreateSubreport).ConfigureAwait(false);
                return (bytes, layout, clock);
            });
            CarryClocks(revision, inserted.bytes, inserted.layout, inserted.clock);
            staged = inserted.bytes;
            surface.ShowLayout(inserted.layout, false, preserveSelection: true, insertedName: insertion.Name);
            var afterSelection = surface.Selection;
            surface.RecordGroupEdit(() => RestoreGroupState(revision, beforeLayout, beforeSelection, edits),
                () => RestoreGroupState(inserted.bytes, inserted.layout, afterSelection, null));
        }, surface.ShowError);
        if (ErrorHandler.Succeeded(result)) surface.FocusOutline();
    }

    private void InsertGroup(TemplateNewGroup group)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        surface.CommitTextEdit();
        if (!QueryEdit()) return;
        int result = RunOperation(() =>
        {
            var before = Working;
            var beforeLayout = surface.RootLayout;
            var pending = surface.Changes();
            var beforeSelection = surface.Selection;
            var inserted = ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                var bytes = await EngineClient.SaveAsync(before, pending, insertGroup: group).ConfigureAwait(false);
                return (bytes, layout: await EngineClient.InspectAsync(bytes).ConfigureAwait(false));
            });
            var scope = TemplateSubreport.All(inserted.layout).FirstOrDefault(d => d.Id == group.Scope);
            var previous = TemplateSubreport.All(beforeLayout).Single(d => d.Id == group.Scope);
            var oldIds = new HashSet<string>(previous.Layout.Groups.Select(g => g.Id), StringComparer.Ordinal);
            var added = scope?.Layout.Groups.SingleOrDefault(g => !oldIds.Contains(g.Id) && g.Field == group.Field && g.Order == group.Order);
            if (added == null) throw new InvalidDataException("The engine could not reopen the new group in this report.");
            var afterSelection = (group.Scope, (string?)null, (string?)added.Id);
            CarryClocks(before, inserted.bytes, inserted.layout);
            staged = inserted.bytes;
            surface.ShowLayout(inserted.layout, false, preserveSelection: true, selection: afterSelection);
            surface.RecordGroupEdit(() => RestoreGroupState(before, beforeLayout, beforeSelection, pending),
                () => RestoreGroupState(inserted.bytes, inserted.layout, afterSelection, null));
        }, surface.ShowError);
        if (ErrorHandler.Succeeded(result)) surface.FocusOutline();
    }

    private void InsertCrossTab(TemplateNewCrossTab crossTab)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        surface.CommitTextEdit();
        if (!QueryEdit()) return;
        int result = RunOperation(() =>
        {
            var before = Working;
            var beforeLayout = surface.RootLayout;
            var pending = surface.Changes();
            var beforeSelection = surface.Selection;
            var inserted = ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                var bytes = await EngineClient.SaveAsync(before, pending, crossTab: crossTab).ConfigureAwait(false);
                return (bytes, layout: await EngineClient.InspectAsync(bytes).ConfigureAwait(false));
            });
            // The report names the new grid: select the one cross-tab that was not there before.
            string[] Grids(TemplateLayout root) => TemplateSubreport.All(root).Where(d => d.Id == crossTab.Scope)
                .SelectMany(d => d.Layout.Sections).SelectMany(s => s.Objects).Where(o => o.Kind == "Cross-tab").Select(o => o.Name).ToArray();
            var old = new HashSet<string>(Grids(beforeLayout), StringComparer.Ordinal);
            var added = Grids(inserted.layout).Where(name => !old.Contains(name)).ToArray();
            if (added.Length != 1) throw new InvalidDataException("The engine could not reopen the new cross-tab in this report.");
            CarryClocks(before, inserted.bytes, inserted.layout);
            staged = inserted.bytes;
            surface.ShowLayout(inserted.layout, false, preserveSelection: true, insertedName: added[0]);
            var afterSelection = surface.Selection;
            surface.RecordGroupEdit(() => RestoreGroupState(before, beforeLayout, beforeSelection, pending),
                () => RestoreGroupState(inserted.bytes, inserted.layout, afterSelection, null));
        }, surface.ShowError);
        if (ErrorHandler.Succeeded(result)) surface.FocusOutline();
    }

    private void InsertGroupSummary(TemplateGroupSummary summary)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, summary: summary), null, summary.GroupId);
    }

    private void DeleteControl(string id)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, deleteControl: id), null);
    }

    private void SetDrawingDestination(TemplateDestination destination)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        int? placement = surface.FormatTargetForSelection() is { Index: >= 0 } target ? target.Index : null;
        ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, destination: destination),
            destination.Id, formatIndex: placement);
    }

    private bool SetSubreportLinks(TemplateSubreportLinkChange[] links, int? index)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, subreportLinks: links), null,
            formatIndex: index, focusOutline: false);
    }

    private void SetPictureBinding(TemplatePictureBinding binding)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, pictureBinding: binding), null, pictureIndex: binding.PictureIndex);
    }

    private async Task<TemplatePropertySheet> InspectFormatAsync(TemplateFormatTarget target) =>
        await EngineClient.InspectFormatAsync(await PreviewBytesAsync().ConfigureAwait(false), target).ConfigureAwait(false);

    private async Task<TemplateTextEditor> InspectTextAsync(TemplateTextTarget target) =>
        await EngineClient.InspectTextAsync(await PreviewBytesAsync().ConfigureAwait(false), target).ConfigureAwait(false);

    // Returns null, or the engine's message for the dialog.
    private string? SetTextContent(TemplateTextContent content)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string? error = null;
        bool changed = ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, textContent: content), null,
            formatIndex: content.Index, focusOutline: false, reportError: message => error = message);
        return changed ? null : error ?? "The report could not be changed. Check write access and try again.";
    }

    private async Task<string> CheckObjectFormatAsync(TemplateObjectFormat change)
    {
        change.AllowDiagonalLines = surface.Extended;
        return await EngineClient.CheckObjectFormatAsync(await PreviewBytesAsync().ConfigureAwait(false), change).ConfigureAwait(false);
    }

    // Format Object focuses the outline after its modal dialog closes, and diagonal SetBounds
    // keeps focus on the control that initiated the move/resize.
    private bool SetObjectFormat(TemplateObjectFormat format)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return SetObjectFormat(format, false);
    }

    private bool SetObjectFormat(TemplateObjectFormat format, bool focusOutline)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        format.AllowDiagonalLines = surface.Extended;
        return ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, format:format), format.Target.Section.HasValue ? surface.Selection.Control : null,
            selectGroup:format.Target.Group, formatIndex:format.Target.Index >= 0 ? format.Target.Index : null, focusOutline:focusOutline);
    }

    private bool SetPrintDateAndTime(TemplatePrintDateAndTime setting)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        int? placement = surface.FormatTargetForSelection() is { Index: >= 0 } target ? target.Index : null;
        return ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, printDateAndTime: setting),
            surface.Selection.Control, selectGroup: surface.Selection.Group, formatIndex: placement, focusOutline: false);
    }

    private bool SetScript(TemplateScript script)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, script: script), null, focusOutline: false);
    }

    // One Field Explorer parameter command as one undo step. Returns null, or the engine's message
    // for the dialog that sent the change.
    private string? SetParameter(TemplateParameterChange change)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // Deleting a parameter deletes its placed fields. The controls after them get other format
        // indexes, so the selection goes instead of moving to another control.
        int placed = TemplateSubreport.All(surface.RootLayout).FirstOrDefault(d => d.Id == change.Scope)?.Layout.ParameterDefinitions?
            .FirstOrDefault(p => p.Definition.Name == change.Name)?.PlacedCount ?? 0;
        bool keep = change.Action != "Delete" || placed == 0;
        int? placement = keep && surface.FormatTargetForSelection() is { Index: >= 0 } target ? target.Index : null;
        string? error = null;
        bool changed = ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, parameter: change),
            keep ? surface.Selection.Control : null, selectGroup: surface.Selection.Group, formatIndex: placement, focusOutline: false,
            reportError: message => error = message);
        return changed ? null : error ?? "The report could not be changed. Check write access and try again.";
    }

    private string? InsertRunningTotal(TemplateNewRunningTotal total)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string? error = null;
        int? placement = surface.FormatTargetForSelection() is { Index: >= 0 } target ? target.Index : null;
        bool changed = ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, runningTotal: total),
            surface.Selection.Control, selectGroup: surface.Selection.Group, formatIndex: placement, focusOutline: false,
            reportError: message => error = message);
        return changed ? null : error ?? "The report could not be changed. Check write access and try again.";
    }

    private string? SetRunningTotal(TemplateRunningTotalChange change)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        int placed = TemplateSubreport.All(surface.RootLayout).FirstOrDefault(d => d.Id == change.Scope)?.Layout.RunningTotalEntries?
            .FirstOrDefault(r => r.Name == change.Name)?.PlacedCount ?? 0;
        bool keep = change.Action != "Delete" || placed == 0;
        int? placement = keep && surface.FormatTargetForSelection() is { Index: >= 0 } target ? target.Index : null;
        string? error = null;
        bool changed = ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, runningTotalChange: change),
            keep ? surface.Selection.Control : null, selectGroup: surface.Selection.Group, formatIndex: placement, focusOutline: false,
            reportError: message => error = message, skipIfUnchanged: true);
        return changed ? null : error ?? "The report could not be changed. Check write access and try again.";
    }

    private bool SetRecordSort(TemplateRecordSortChange change)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, recordSort: change), null);
    }

    private string? SetGroupOrder(TemplateGroupOrderChange change)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string? error = null;
        bool changed = ChangeControl((bytes, pending) => EngineClient.SaveAsync(bytes, pending, groupOrder: change),
            null, selectGroup: change.Group, focusOutline: false, reportError: message => error = message, skipIfUnchanged: true);
        return changed ? null : error ?? "The report could not be changed. Check write access and try again.";
    }

    private bool ChangeControl(Func<byte[], TemplateChanges, Task<byte[]>> change, string? selectId, string? selectGroup = null, int? pictureIndex = null, int? formatIndex = null, bool focusOutline = true,
        Action<string>? reportError = null, bool skipIfUnchanged = false)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // The change is applied on top of the pending edits, so an open caption edit goes in first.
        surface.CommitTextEdit();
        if (!QueryEdit()) return false;
        int result = RunOperation(() =>
        {
            var before = Working;
            var beforeLayout = surface.RootLayout;
            var pending = surface.Changes();
            bool hadPending = surface.IsDirty;
            var beforeSelection = surface.Selection;
            var edited = ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                var bytes = await change(before, pending).ConfigureAwait(false);
                if (skipIfUnchanged && !hadPending && bytes.SequenceEqual(before))
                    return (bytes, layout: (TemplateLayout?)null);
                return (bytes, layout: (TemplateLayout?)await EngineClient.InspectAsync(bytes).ConfigureAwait(false));
            });
            if (edited.layout == null) return;
            if (pictureIndex.HasValue)
                selectId = TemplateSubreport.All(edited.layout).Single(d => d.Id == beforeSelection.Scope).Layout.Sections
                    .SelectMany(s => s.Objects).Single(o => o.DatabasePictureIndex == pictureIndex).Id;
            if (formatIndex.HasValue)
                selectId = TemplateSubreport.All(edited.layout).Single(d => d.Id == beforeSelection.Scope).Layout.Sections
                    .SelectMany(s => s.Objects).Single(o => o.FormatIndex == formatIndex).Id;
            var afterSelection = (beforeSelection.Scope, selectId, selectGroup);
            CarryClocks(before, edited.bytes, edited.layout);
            staged = edited.bytes;
            surface.ShowLayout(edited.layout, false, preserveSelection: true, selection: afterSelection);
            surface.RecordGroupEdit(() => RestoreGroupState(before, beforeLayout, beforeSelection, pending),
                () => RestoreGroupState(edited.bytes, edited.layout, afterSelection, null));
        }, reportError ?? surface.ShowError);
        if (focusOutline && ErrorHandler.Succeeded(result)) surface.FocusOutline();
        return ErrorHandler.Succeeded(result);
    }

    private RestoreRevision CaptureRevision()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var bytes = Working;
        var layout = surface.RootLayout;
        var selection = surface.Selection;
        return pending => RestoreGroupState(bytes, layout, selection, pending);
    }

    private bool RestoreGroupState(byte[] bytes, TemplateLayout layout,
        (string Scope, string? Control, string? Group) selection, TemplateChanges? pending)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!QueryEdit()) return false;
        int result = RunOperation(() =>
        {
            // A save between Undo and Redo can make the restored revision plus its pending edits the
            // disk revision. SettleHistoryStep checks that after the step, as for every other step.
            bool savedDesign = !PendingClocks(bytes).Any() && (ReferenceEquals(bytes, original) || bytes.SequenceEqual(original));
            staged = savedDesign ? null : bytes;
            surface.ShowLayout(layout, false, preserveSelection: true, selection: selection, pending: pending);
        }, surface.ShowError);
        if (ErrorHandler.Succeeded(result)) surface.FocusOutline();
        return ErrorHandler.Succeeded(result);
    }

    public int Load(string name, uint mode, int readOnly)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return RunOperation(() =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string path = Path.GetFullPath(string.IsNullOrEmpty(name) ? moniker : name);
            var result = ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                string resolved = await Task.Run(() => EditorFile.ResolvePath(path)).ConfigureAwait(false);
                var bytes = await Task.Run(() => EditorFile.Read(resolved)).ConfigureAwait(false);
                var layout = await EngineClient.InspectAsync(bytes).ConfigureAwait(false);
                return (bytes, layout, resolved);
            });
            staged = null;
            surface.ShowLayout(result.layout, readOnly != 0);
            moniker = path;
            sourcePath = result.resolved;
            original = committed = result.bytes;
            savedNewClocks = Array.Empty<TemplateNewClock>();
            openedReadOnly = readOnly != 0;
            NotifyDirty(false);
        });
    }

    public int Save(string name, int remember, uint format)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // Saving while Edit Text Object is open writes the typed caption, as Crystal Reports does.
        surface.CommitTextEdit();
        return RunOperation(() =>
        {
            if (format != 0 || original.Length == 0) throw new InvalidOperationException("No report is open.");
            string target = Path.GetFullPath(string.IsNullOrEmpty(name) ? moniker : name);
            var edits = surface.Changes();
            var design = original;
            var before = committed;
            var revision = Working;
            var origins = ClocksFor(revision);
            var clocks = origins.Except(savedNewClocks).ToArray();
            var saved = ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                string resolved = await Task.Run(() => EditorFile.ResolvePath(target)).ConfigureAwait(false);
                bool sameFile = string.Equals(moniker, target, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(sourcePath, resolved, StringComparison.OrdinalIgnoreCase);
                if (sameFile && openedReadOnly) throw new UnauthorizedAccessException("Use Save As to write a read-only report to a new file.");
                var bytes = edits.Count == 0 ? revision : await EngineClient.SaveAsync(revision, edits).ConfigureAwait(false);
                var layout = edits.Count == 0 ? null : await EngineClient.InspectAsync(bytes).ConfigureAwait(false);
                var file = await SaveClocksAsync(bytes, design, before, true, clocks).ConfigureAwait(false);
                await Task.Run(() => EditorFile.Write(resolved, file, sameFile ? before : null)).ConfigureAwait(false);
                return (bytes, file, layout, sameFile, resolved);
            });
            if (saved.sameFile || remember != 0)
            {
                moniker = target;
                sourcePath = saved.resolved;
                original = saved.bytes;
                committed = saved.file;
                savedNewClocks = origins;
                if (origins.Length > 0) newChildClocks.GetValue(saved.bytes, _ => origins);
                staged = null;
                openedReadOnly = false;
                if (saved.layout != null) surface.ShowLayout(saved.layout, false, preserveSelection: true);
                else { surface.MarkWritable(); NotifyDirty(false); }
            }
        }, surface.ShowError);
    }

    public int SaveDocData(VSSAVEFLAGS flags, out string? newName, out int canceled)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        newName = null;
        canceled = 0;
        surface.CommitTextEdit();
        if (flags is VSSAVEFLAGS.VSSAVE_Save or VSSAVEFLAGS.VSSAVE_SilentSave)
        {
            if (site.GetService(typeof(SVsQueryEditQuerySave)) is not IVsQueryEditQuerySave2 query) return VSConstants.E_UNEXPECTED;
            int hr = query.QuerySaveFile(moniker, 0, null, out uint result);
            if (ErrorHandler.Failed(hr)) return hr;
            switch ((tagVSQuerySaveResult)result)
            {
                case tagVSQuerySaveResult.QSR_SaveOK: break;
                case tagVSQuerySaveResult.QSR_ForceSaveAs: flags = VSSAVEFLAGS.VSSAVE_SaveAs; break;
                case tagVSQuerySaveResult.QSR_NoSave_Continue: return VSConstants.S_OK;
                case tagVSQuerySaveResult.QSR_NoSave_Cancel: canceled = 1; return VSConstants.S_OK;
                default: return VSConstants.E_FAIL;
            }
        }
        if (site.GetService(typeof(SVsUIShell)) is not IVsUIShell shell) return VSConstants.E_UNEXPECTED;
        return shell.SaveDocDataToFile(flags, this, moniker, out newName, out canceled);
    }

    public int GetClassID(out Guid id) { id = typeof(ReportEditorFactory).GUID; return VSConstants.S_OK; }
    public int GetGuidEditorType(out Guid id) { id = typeof(ReportEditorFactory).GUID; return VSConstants.S_OK; }
    public int GetCurFile(out string name, out uint format) { name = moniker; format = 0; return VSConstants.S_OK; }
    public int GetFormatList(out string formats) { formats = "Crystal Reports (*.rpt)\n*.rpt\n\n"; return VSConstants.S_OK; }
    public int IsDirty(out int dirty) { dirty = HasChanges ? 1 : 0; return VSConstants.S_OK; }
    public int IsDocDataDirty(out int dirty) { dirty = HasChanges ? 1 : 0; return VSConstants.S_OK; }
    public int IsDocDataReloadable(out int reloadable) { reloadable = 1; return VSConstants.S_OK; }
    public int LoadDocData(string name) { ThreadHelper.ThrowIfNotOnUIThread(); return Load(name, 0, 0); }
    public int ReloadDocData(uint flags) { ThreadHelper.ThrowIfNotOnUIThread(); return Load(moniker, 0, openedReadOnly ? 1 : 0); }
    public int OnRegisterDocData(uint docCookie, IVsHierarchy hierarchy, uint item) { cookie = docCookie; return VSConstants.S_OK; }
    public int RenameDocData(uint flags, IVsHierarchy hierarchy, uint item, string newName)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return RunOperation(() =>
        {
            string path = Path.GetFullPath(newName);
            sourcePath = EditorFile.ResolvePath(path);
            moniker = path;
        });
    }
    public int SaveCompleted(string name) => VSConstants.S_OK;
    public int InitNew(uint format) => VSConstants.E_NOTIMPL;
    public int SetUntitledDocPath(string name) => VSConstants.E_NOTIMPL;
    int IVsPersistDocData.Close() { cookie = 0; surface.Close(); ClosePropertyBrowser(); return VSConstants.S_OK; }
}
