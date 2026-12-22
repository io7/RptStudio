namespace RptStudio.Core;

/// <summary>
/// The "Create" subreport link action: add the <c>Pm-</c> parameter to the child and link it on the placement as one edit,
/// so that one undo removes both.
/// </summary>
public sealed partial class ReportDocument
{
    private byte[] LinkNewParameter(SubreportLinkChange change, LayoutObject placement, ReportDefinitionPart part,
        NativeSubreportLink.Table table, SubreportLinkField? field)
    {
        // The layout lists the sources that a link can use as they are. Look further so that the refusal can name the reason.
        field ??= NativeSubreportLink.Sources(part).GetValueOrDefault(change.Source ?? "");
        if (field == null) throw new ArgumentException("Choose a parent database field, formula or single-value parameter.");
        string name = NativeSubreportLink.NewParameterName(field.Source);
        if (!name.Equals(change.Parameter, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"A new link parameter for this source takes the name '{name}'.");
        var (child, _) = WritableScope(placement.SubreportId!);
        var authoring = NativeParameterAuthoring.Read(child, NativeParameterAuthoring.LinkedIds(rootPart!), true);
        if (authoring.Parameters.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            // Another placement of this report may have created it. Link it when it can take this value.
            if (table.Existing.Any(l => l.Parameter.Equals(name, StringComparison.OrdinalIgnoreCase)) ||
                placement.OtherSubreportLinks?.Any(l => l.Parameter.Equals(name, StringComparison.OrdinalIgnoreCase)) == true)
                throw new ArgumentException($"This placement already links '{existing.Name}'. Change that link instead.");
            var target = table.Available.SingleOrDefault(p => p.Parameter == existing.Name);
            if (target == null || target.Type != field.ParameterType)
                throw new ArgumentException($"The subreport already has a parameter field '{existing.Name}' that cannot take this value. " +
                    "It has another value type, takes several values or a range, or has a stored form that RptStudio cannot link.");
            return ApplySubreportLink(change with { Action = "Add", Parameter = target.Parameter });
        }
        if (NativeSubreportLink.NewParameterType(field.ParameterType) is not { } type)
            throw new ArgumentException("RptStudio creates link parameters for Number and String values. " +
                "For another type, create the parameter field in the subreport first and then link it.");
        // A stored link can name a number that has no definition. A new parameter must not revive it.
        var linked = NativeParameterAuthoring.LinkedIds(rootPart!);
        int id = NativeParameterAuthoring.NextId(rootPart!, original);
        if (linked.Count > 0) id = Math.Max(id, linked.Max() + 1);
        if (id > ushort.MaxValue) throw new ArgumentException("The report has no free parameter number.");
        var created = authoring.CreateLink(name, type, id);
        byte[] link = NativeSubreportLink.Add(part, table, new(name, field.ParameterType) { EngineId = id }, field);
        byte[] bytes = WriteCopy(root =>
        {
            ReplaceContents(root, child, storage => ParameterContents(storage, child, created));
            ReplaceContents(root, part, _ => link);
        });
        // Read the result back before it leaves this method: the link has to resolve to the new parameter.
        var reread = Open(bytes);
        if (reread.controls.GetValueOrDefault(placement.Id)?.SubreportLinks?.Any(l => l.Parameter == name) != true)
            throw new ArgumentException("RptStudio cannot link a new parameter in this subreport.");
        return bytes;
    }

    // Placements of one embedded report share its record selection. A comparison with a new parameter would filter every
    // one of them, so each needs its own link to that parameter.
    private void CheckNewParameterSelections(IReadOnlyList<SubreportLinkChange> changes, byte[] bytes)
    {
        var added = changes.Where(c => c.Action == "Create" && c.SelectData == true).ToArray();
        if (added.Length == 0) return;
        var result = Open(bytes);
        foreach (var change in added)
        {
            var placement = controls[change.Id];
            var (child, _) = WritableScope(placement.SubreportId!);
            if (NativeParameterAuthoring.Read(child, new HashSet<int>(), true).Parameters
                .Any(p => p.Name.Equals(change.Parameter, StringComparison.OrdinalIgnoreCase))) continue;
            var (_, parent) = result.WritableScope(change.Id[..change.Id.LastIndexOf(':')]);
            if (parent.Sections.SelectMany(s => s.Objects).Any(o => o.SubreportId == placement.SubreportId &&
                    o.SubreportLinks?.Any(l => l.Parameter.Equals(change.Parameter, StringComparison.OrdinalIgnoreCase)) != true))
                throw new ArgumentException("Another placement uses this subreport, and selecting data with a new parameter would filter it too. " +
                    "Link an existing parameter on this placement, or clear Select data in subreport based on field.");
        }
    }
}
