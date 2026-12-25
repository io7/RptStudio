using OpenMcdf;

namespace RptStudio.Core;

public sealed partial class ReportDocument
{
    /// <summary>
    /// Create, edit, rename or delete a parameter field of the main report or a subreport, as the Field Explorer does.
    /// An edit that changes nothing returns the original bytes.
    /// </summary>
    public byte[] SetParameter(ParameterChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (part, _) = WritableScope(change.Scope);
        var authoring = NativeParameterAuthoring.Read(part, NativeParameterAuthoring.LinkedIds(rootPart!), part.Scope.Length > 0);
        switch (change.Action)
        {
            case "Create":
                var created = authoring.Create(change.Definition ?? throw new ArgumentException("Enter the parameter definition."),
                    NativeParameterAuthoring.NextId(rootPart!, original));
                return WriteParameters(part, created);
            case "Edit":
                return authoring.Edit(change.Name ?? "", change.Definition ?? throw new ArgumentException("Enter the parameter definition.")) is { } edited
                    ? WriteParameters(part, edited) : (byte[])original.Clone();
            case "Rename":
                return authoring.Rename(change.Name ?? "", change.NewName ?? "") is { } renamed
                    ? WriteParameters(part, renamed) : (byte[])original.Clone();
            case "Delete":
                return DeleteParameter(part, authoring, change);
            default:
                throw new ArgumentException("Choose Create, Edit, Rename or Delete for the parameter field.");
        }
    }

    // Placed fields of the parameter are deleted with it, as SP40 does (probe u2/del_placed). Any other use refuses the delete.
    private byte[] DeleteParameter(ReportDefinitionPart part, NativeParameterAuthoring authoring, ParameterChange change)
    {
        string name = change.Name ?? "";
        var target = authoring.Parameters.Where(p => p.Name == name).ToArray();
        if (target.Length != 1) throw new ArgumentException("Choose a parameter field of this report.");
        if (target[0].Problem is { } problem) throw new ArgumentException(problem);
        var others = authoring.Uses(name).Where(u => !u.Placement).Select(u => u.Text).Distinct().ToArray();
        if (others.Length > 0) throw new ArgumentException("Field is in use. Used by: " + string.Join(", ", others) + ".");
        var placed = part.Controls.Where(c => ("?" + name).Equals(c.Reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (NativeSubreportLink.Selections(part, rootPart).Any(s => s.Pool == NativeFieldPool.Parameter.Pool && s.Slot == target[0].Slot))
            throw new ArgumentException("Field is in use. Used by: a subreport link that selects data on this parameter.");
        if (placed.Length == 0) return RemoveParameter(part, authoring, name, []);
        if (placed.Any(c => !controls.TryGetValue(c.Id, out var obj) || !obj.CanDelete))
            throw new ArgumentException("RptStudio cannot delete a placed field of this parameter. Delete it in SAP Crystal Reports first.");
        var current = this;
        // Later placements first, so the record IDs of the earlier ones stay valid.
        foreach (var control in placed.OrderByDescending(c => c.Start))
            current = Open(current.DeleteControl(control.Id));
        // DeleteControl leaves the formula pool intact. Retire only the hooks that disappeared
        // with these placements, never a condition that another object or section still shares.
        var (remaining, _) = current.WritableScope(change.Scope);
        var hooks = NativeConditions.CountUses(placed.SelectMany(c => c.FormatRecords(part.Records)).ToList());
        var kept = NativeConditions.CountUses(remaining.Records);
        var updated = NativeParameterAuthoring.Read(remaining, NativeParameterAuthoring.LinkedIds(current.rootPart!), remaining.Scope.Length > 0);
        return current.RemoveParameter(remaining, updated, name, hooks.Keys.Except(kept.Keys));
    }

    // A link in the parent design can select on a later parameter of this subreport. It stores that parameter's slot alone.
    private byte[] RemoveParameter(ReportDefinitionPart part, NativeParameterAuthoring authoring, string name, IEnumerable<int> removedHooks)
    {
        int slot = authoring.Parameters.Single(p => p.Name == name).Slot;
        byte[] report = WriteParameters(part, authoring.Delete(name, removedHooks, rootPart));
        var later = NativeSubreportLink.Selections(part, rootPart).Where(s => s.Pool == NativeFieldPool.Parameter.Pool && s.Slot > slot);
        foreach (var links in later.GroupBy(s => s.Owner))
            report = Open(report).WriteContents(links.Key, NativeSubreportLink.MoveSelections(links.Key, links, old => old - 1));
        return report;
    }

    private byte[] WriteParameters(ReportDefinitionPart part, NativeParameterAuthoring.Result result) =>
        WriteContents(part, storage => ParameterContents(storage, part, result));

    // Writes the design's PromptManager stream and returns its new Contents.
    private static byte[] ParameterContents(Storage storage, ReportDefinitionPart part, NativeParameterAuthoring.Result result)
    {
        if (result.Prompts == null)
        {
            if (storage.ContainsEntry("PromptManager")) storage.Delete("PromptManager");
        }
        else
        {
            using var stream = storage.TryOpenStream("PromptManager", out var existing) ? existing : storage.CreateStream("PromptManager");
            stream.SetLength(result.Prompts.Length);
            stream.Position = 0;
            stream.Write(result.Prompts);
        }
        return ContentsCodec.Encode(result.Payload, part.Envelope);
    }
}
