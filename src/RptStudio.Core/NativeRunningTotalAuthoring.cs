using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Serialization;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record RunningTotalChange(string Scope, string Action, string? Name = null,
    NewRunningTotal? Definition = null, string? NewName = null);

public sealed record LayoutRunningTotalEntry(string Name, string Function, string Field,
    bool CanEdit, bool CanRename, bool CanDelete)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Parameter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecondaryField { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunningTotalWhen? Evaluate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunningTotalWhen? Reset { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReadOnlyReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Restriction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Uses { get; init; }
    public int PlacedCount { get; init; }
}

/// <summary>
/// Field Explorer running-total authoring for one report design: Edit, Rename and Delete keep the
/// tag-128 record, the field-manager census, placements, formulas and condition formulas in step.
/// </summary>
internal sealed class NativeRunningTotalAuthoring
{
    internal sealed record Use(string Text, bool Formula, bool Placement, bool Renamable);

    internal sealed record Item(int Slot, TslvRecord Record, NativeRunningTotal Native, LayoutRunningTotal Described)
    {
        internal bool CanEdit { get; init; }
        internal string? EditProblem { get; init; }
        internal RunningTotalWhen? Evaluate { get; init; }
        internal RunningTotalWhen? Reset { get; init; }
    }

    private readonly ReportDefinitionPart part;
    private readonly ReportLayout? layout;
    private readonly RunningTotalOptions? options;
    internal IReadOnlyList<Item> Items { get; }
    internal string? Problem { get; }

    private NativeRunningTotalAuthoring(ReportDefinitionPart part, ReportLayout? layout, RunningTotalOptions? options,
        IReadOnlyList<Item> items, string? problem) =>
        (this.part, this.layout, this.options, Items, Problem) = (part, layout, options, items, problem);

    internal static NativeRunningTotalAuthoring Read(ReportDefinitionPart part, ReportLayout? layout,
        RunningTotalOptions? options, IReadOnlyList<NativeRunningTotal> totals, IReadOnlyList<LayoutRunningTotal> described,
        IReadOnlyList<LayoutGroup> groups)
    {
        string? problem = null;
        if (part.Scope.Length != 0) problem = "Running totals can only be edited in the main report.";
        var pool = NativeFieldPool.Locate(part.Payload, part.Records);
        if (pool == null) problem ??= "This report has no field list that RptStudio can update.";
        else if (!pool.Consistent(NativeFieldPool.RunningTotal)) problem ??= "The report's running total count does not match its running total fields.";
        var records = pool?.Entries(NativeFieldPool.RunningTotal) ?? [];
        if (problem == null && (records.Count != totals.Count || described.Count != totals.Count))
            problem = "RptStudio cannot read every running total definition in this report.";
        if (problem == null)
        {
            var names = totals.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (names.Count != totals.Count || !names.SetEquals(described.Select(d => d.Name)))
                problem = "RptStudio cannot match every running total name in this report.";
        }
        var items = new List<Item>();
        if (problem == null)
        {
            var describedByName = described.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
            for (int slot = 0; slot < totals.Count; slot++)
            {
                var native = totals[slot];
                var desc = describedByName[native.Name];
                var (canEdit, editProblem, evalWhen, resetWhen) = CheckEditable(native, desc, options, groups);
                items.Add(new(slot, records[slot], native, desc)
                {
                    CanEdit = canEdit,
                    EditProblem = editProblem,
                    Evaluate = evalWhen,
                    Reset = resetWhen
                });
            }
        }
        return new(part, layout, options, items, problem);
    }

    private static (bool CanEdit, string? Problem, RunningTotalWhen? Evaluate, RunningTotalWhen? Reset) CheckEditable(
        NativeRunningTotal native, LayoutRunningTotal desc, RunningTotalOptions? options, IReadOnlyList<LayoutGroup> groups)
    {
        if (options == null) return (false, "This report has no declared database fields for running total editing.", null, null);
        var source = options.Sources.FirstOrDefault(s => s.Source == native.Summarized);
        var function = options.Functions.FirstOrDefault(f => f.Name == desc.Function);
        if (source == null || function == null || function.NumericOnly && !source.Numeric)
            return (false, "RptStudio cannot edit a running total whose summarized field or summary type is unsupported.", null, null);
        if (function.Argument is "Weight" or "SecondField" &&
            !options.Sources.Any(s => s.Numeric && s.Source == native.Secondary))
            return (false, "RptStudio cannot edit a running total whose second field is unavailable.", null, null);
        if (function.Argument == "Percentile" && native.Parameter is not (>= 0 and <= 100) ||
            function.Argument == "Rank" && native.Parameter is not (>= 1 and <= ushort.MaxValue))
            return (false, "RptStudio cannot edit a running total with an out-of-range rank or percentile.", null, null);
        if (!TryTrigger(native.Evaluate, options, groups, out var evalWhen) ||
            !TryTrigger(native.Reset, options, groups, out var resetWhen))
            return (false, "RptStudio cannot edit a running total that uses a condition formula or unavailable group/field trigger.", null, null);
        return (true, null, evalWhen, resetWhen);
    }

    private static bool TryTrigger(RunningTotalTrigger trigger, RunningTotalOptions options, IReadOnlyList<LayoutGroup> groups,
        out RunningTotalWhen? when)
    {
        when = null;
        switch (trigger.Kind)
        {
            case 0: return true;
            case 1:
                if (trigger.Field == null || !options.Sources.Any(s => s.Source == trigger.Field)) return false;
                when = new(Field: trigger.Field);
                return true;
            case 2:
                if (trigger.Group is <= 0 or > ushort.MaxValue || trigger.Group > groups.Count ||
                    groups[trigger.Group - 1].Id != ":g" + (trigger.Group - 1).ToString(CultureInfo.InvariantCulture))
                    return false;
                when = new(Group: trigger.Group);
                return true;
            default:
                return false;
        }
    }

    private static bool Refers(NativeFormula formula, string reference) =>
        formula.Dependencies.Any(d => d.Name.Equals(reference, StringComparison.OrdinalIgnoreCase)) ||
        FormulaReferences.Mentions(formula.Text, formula.Basic, reference);

    internal IReadOnlyList<Use> Uses(string name)
    {
        string reference = "#" + name;
        var uses = new List<Use>();
        foreach (var formula in part.Formulas.OfType<NativeFormula>().Where(f => Refers(f, reference)))
        {
            var locations = ConditionLocations(formula).ToArray();
            if (formula.Purpose == 6 || locations.Length > 0)
            {
                foreach (string location in locations.DefaultIfEmpty("Conditional formatting formula"))
                    uses.Add(new(location, true, false, true));
                continue;
            }
            uses.Add(new(formula.Purpose switch
            {
                0 => "Formula @" + formula.Name,
                1 => "Record selection formula",
                2 => "Group selection formula",
                8 => "Running total condition formula",
                23 => "Saved data selection formula",
                _ => "Formula " + formula.Name
            }, true, false, true));
        }
        int placed = part.Controls.Count(c => reference.Equals(c.Reference, StringComparison.OrdinalIgnoreCase));
        if (placed > 0) uses.Add(new(placed == 1 ? "Placed on the report" : $"Placed on the report {placed} times", false, true, true));
        foreach (var (index, link) in part.Records.Index())
            if (link.Tag == 262 && link.Data.Length > 6 && link.ReadMutf8String(2, out _) is { } source &&
                source.Equals(reference, StringComparison.OrdinalIgnoreCase))
            {
                var owner = part.Controls.FirstOrDefault(c => c.Subdocument != null && c.Start < index && index < c.End);
                uses.Add(new(owner == null ? "Subreport link" : "Subreport link to " + owner.Name, false, false, false));
            }
        return uses;
    }

    private IEnumerable<string> ConditionLocations(NativeFormula formula)
    {
        foreach (var (control, condition) in part.Conditions)
            if (condition == formula) yield return "Suppress formula of " + control.Name;
        foreach (var (control, rules) in part.ObjectFormatRules)
            foreach (var rule in rules)
                if (rule.Formula == formula) yield return $"{rule.Label} formula of {control.Name}";
        foreach (var (section, rules) in part.SectionFormatRules)
            foreach (var rule in rules)
                if (rule.Formula == formula) yield return $"{rule.Label} formula in section {section + 1}";
    }

    internal LayoutRunningTotalEntry[] DescribeEntries(IReadOnlyDictionary<string, LayoutObject>? controls)
    {
        if (Problem != null) return [];
        return Items.Select(item =>
        {
            var uses = Uses(item.Native.Name);
            bool referenced = uses.Any(u => !u.Placement);
            var placed = part.Controls.Where(c => ("#" + item.Native.Name).Equals(c.Reference, StringComparison.OrdinalIgnoreCase)).ToArray();
            bool placementsDeletable = placed.Length == 0 || controls == null ||
                placed.All(c => controls.TryGetValue(c.Id, out var obj) && obj.CanDelete);
            bool canRename = uses.All(u => u.Renamable) && placed.All(CanRenameControl);
            bool canDelete = !referenced && placementsDeletable;
            string? restriction = uses.FirstOrDefault(u => !u.Renamable) is { } blocker
                ? $"{blocker.Text} uses this running total and prevents Rename and Delete."
                : referenced ? "A formula uses this running total and prevents Delete."
                : !placementsDeletable ? "A placed field of this running total cannot be deleted in RptStudio." : null;
            return new LayoutRunningTotalEntry(item.Native.Name, item.Described.Function, item.Described.Field,
                item.CanEdit, canRename, canDelete)
            {
                Parameter = item.Described.Parameter,
                SecondaryField = item.Described.SecondaryField,
                Evaluate = item.Evaluate,
                Reset = item.Reset,
                ReadOnlyReason = item.EditProblem,
                Restriction = restriction,
                Uses = uses.Select(u => u.Text).ToArray(),
                PlacedCount = placed.Length
            };
        }).ToArray();
    }

    private bool CanRenameControl(ControlRecord control)
    {
        var record = part.Records[control.Start];
        return record.Tag == 159 && control.GridId == null && part.Payload[record.StreamOffset] == 0xf8 &&
            record.Data.Length >= 8 && record.Data[0] == 0xf8 && record.Data[1] == 158;
    }

    private Item Find(string? name)
    {
        if (Problem != null) throw new ArgumentException(Problem);
        var matches = Items.Where(i => i.Native.Name.Equals(name, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1) throw new ArgumentException("Choose a running total field of this report.");
        return matches[0];
    }

    internal byte[]? Edit(string name, NewRunningTotal request)
    {
        var item = Find(name);
        if (!item.CanEdit || options == null || layout == null)
            throw new ArgumentException(item.EditProblem ?? "This running total cannot be edited.");
        string trimmed = request.Name?.Trim() ?? "";
        if (!string.Equals(trimmed, item.Native.Name, StringComparison.Ordinal))
            throw new ArgumentException("Use Rename to change the name of a running total.");
        byte[] frame = options.Encode(part, layout, request with { Name = item.Native.Name }, skipNameCheck: true, out var newType);
        byte[] oldFrame = part.Payload.AsSpan(item.Record.StreamOffset, NativeFieldPool.EndOf(part.Records, item.Record) - item.Record.StreamOffset).ToArray();
        if (frame.AsSpan().SequenceEqual(oldFrame)) return null;
        int? oldCategory = ResultCategory(ReadStoredType(item.Record));
        int newCategory = ResultCategory(newType.Type);
        if (oldCategory.HasValue && oldCategory.Value != newCategory)
        {
            var uses = Uses(item.Native.Name);
            if (uses.Any(u => !u.Placement))
                throw new ArgumentException("RptStudio cannot change the result type of a running total that formulas use.");
            if (uses.Any(u => u.Placement))
                throw new ArgumentException("Delete the placed running total fields before you change the running total result type.");
        }
        return NativeFieldPool.Locate(part.Payload, part.Records)!.Replace(item.Record, frame);
    }

    private static byte? ReadStoredType(TslvRecord record128)
    {
        if (!NativeDatabaseFields.Nested(record128.Data, 126, out var total) ||
            !NativeDatabaseFields.Nested(total, 113, out var definition) ||
            definition.Length < 5) return null;
        int length = BinaryPrimitives.ReadInt32BigEndian(definition.AsSpan(0));
        if (length < 1 || 4 + length >= definition.Length) return null;
        return definition[4 + length];
    }

    private static int ResultCategory(byte? type) => type is byte code ? ReportScripts.ResultKind(code) : 0;

    internal byte[]? Rename(string name, string newName)
    {
        var item = Find(name);
        if (layout == null) throw new ArgumentException("Choose a writable main report.");
        string trimmed = RunningTotalOptions.ValidateName(layout, newName, ignoreName: item.Native.Name);
        if (trimmed == item.Native.Name) return null;
        var uses = Uses(item.Native.Name);
        if (uses.FirstOrDefault(u => !u.Renamable) is { } blocked)
            throw new ArgumentException($"RptStudio cannot rename this running total. Used by: {blocked.Text}.");
        string oldReference = "#" + item.Native.Name, newReference = "#" + trimmed;
        var edits = new List<(int Start, int End, byte[] Bytes)>();
        var handled = new List<(int Start, int End)>();
        var payload = part.Payload;
        var formulas = part.Formulas.OfType<NativeFormula>().Where(f => Refers(f, oldReference)).ToArray();
        var placements = part.Controls.Where(c => oldReference.Equals(c.Reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        var strings = StoredReferences(oldReference).ToArray();

        foreach (var formula in formulas)
        {
            bool mentions = FormulaReferences.Mentions(formula.Text, formula.Basic, oldReference);
            string text = mentions ? FormulaReferences.Rename(formula.Text, formula.Basic, oldReference, newReference) : formula.Text;
            if (mentions && (!oldReference.Equals(newReference, StringComparison.OrdinalIgnoreCase) || text != formula.Text))
                FormulaReferences.Check(formula, text, oldReference, newReference);
            var dependencies = formula.Dependencies.Select(d => d.Name.Equals(oldReference, StringComparison.OrdinalIgnoreCase)
                ? new FormulaDependency(newReference, [.. NativeParameterRecord.String(newReference), .. d.Entry.AsSpan(4 + BinaryPrimitives.ReadInt32BigEndian(d.Entry))])
                : d).ToArray();
            using var output = new MemoryStream();
            formula.Write(output, payload, text, dependencies);
            edits.Add((formula.Wrapper.StreamOffset, formula.End, output.ToArray()));
            handled.Add((formula.Wrapper.StreamOffset, formula.End));
        }

        foreach (var control in placements)
        {
            if (!CanRenameControl(control))
                throw new ArgumentException("RptStudio cannot rename a running total that is placed in this kind of object.");
            var record = part.Records[control.Start];
            int binding = 8 + BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(4));
            int size = BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(binding));
            byte[] data = [.. record.Data.AsSpan(0, binding), .. NativeParameterRecord.String(newReference), .. record.Data.AsSpan(binding + 4 + size)];
            int end = record.StreamOffset + 8 + record.Data.Length;
            edits.Add((record.StreamOffset, end, NativeFieldPool.Frame(159, record.Schema, data)));
            handled.Add((record.StreamOffset, end));
        }

        if (strings.Any(at => !handled.Any(h => at >= h.Start && at < h.End)))
            throw new ArgumentException("RptStudio cannot rename this running total: another report object refers to it.");

        byte[] renamed128 = RenameTag128(item.Record, trimmed);
        edits.Add((item.Record.StreamOffset, NativeFieldPool.EndOf(part.Records, item.Record), renamed128));
        return NativeFieldPool.Splice(payload, edits);
    }

    private static byte[] RenameTag128(TslvRecord record128, string newName)
    {
        if (!NativeDatabaseFields.Nested(record128.Data, 126, out var total) ||
            !NativeDatabaseFields.Nested(total, 113, out var definition) ||
            definition.Length < 5)
            throw new ArgumentException("RptStudio cannot rename this running total's stored format.");
        int oldLength = BinaryPrimitives.ReadInt32BigEndian(definition.AsSpan(0));
        if (oldLength < 1 || 4 + oldLength > definition.Length)
            throw new ArgumentException("RptStudio cannot rename this running total's stored format.");
        byte[] newDef = [.. NativeControlWriter.String(newName), .. definition.AsSpan(4 + oldLength)];
        int schema113 = BinaryPrimitives.ReadUInt16BigEndian(total.AsSpan(2));
        byte[] frame113 = NativeFieldPool.Frame(113, schema113, newDef);
        byte[] newTotal = [.. frame113, .. total.AsSpan(8 + definition.Length)];
        int schema126 = BinaryPrimitives.ReadUInt16BigEndian(record128.Data.AsSpan(2));
        byte[] frame126 = NativeFieldPool.Frame(126, schema126, newTotal);
        byte[] new128 = [.. frame126, .. record128.Data.AsSpan(8 + total.Length)];
        return NativeFieldPool.Frame(128, record128.Schema, new128);
    }

    internal byte[] Delete(string name, IEnumerable<int>? removedHooks = null)
    {
        var item = Find(name);
        var uses = Uses(item.Native.Name);
        if (uses.Count > 0)
            throw new ArgumentException("Field is in use." + Describe(uses));
        if (StoredReferences("#" + item.Native.Name).Any())
            throw new ArgumentException("Field is in use. Another report object refers to this running total.");
        var conditionSlots = new List<int>();
        if (item.Native.Reset.Kind == 3 && item.Native.Reset.FormulaSlot >= 0) conditionSlots.Add(item.Native.Reset.FormulaSlot);
        if (item.Native.Evaluate.Kind == 3 && item.Native.Evaluate.FormulaSlot >= 0) conditionSlots.Add(item.Native.Evaluate.FormulaSlot);
        var payload = NativeFieldPool.Locate(part.Payload, part.Records)!.Remove(NativeFieldPool.RunningTotal, item.Slot);
        var later = Items.Where(i => i.Slot > item.Slot).Select(i => ("#" + i.Native.Name, i.Slot)).ToArray();
        foreach (var (reference, slot) in later)
            NativeFieldPool.Renumber(payload, NativeFieldPool.FindReferences(payload, reference, NativeFieldPool.RunningTotal.Pool, slot), slot - 1);
        var formulasToRetire = (removedHooks ?? []).Concat(conditionSlots).Distinct().ToArray();
        if (formulasToRetire.Length > 0) payload = RemoveOrphanedFormulas(payload, formulasToRetire);
        return payload;
    }

    private byte[] RemoveOrphanedFormulas(byte[] payload, IEnumerable<int> candidates)
    {
        var kind = NativeFieldPool.Formula;
        int count = NativeFieldPool.Locate(part.Payload, part.Records)!.Count(kind);
        var removed = new HashSet<int>();
        IEnumerable<NativeFieldPool.Reference> References(NativeFormula formula) =>
            NativeFieldPool.FindReferences(payload, "@" + formula.Name, kind.Pool, formula.Ordinal)
                .Concat(NativeFieldPool.FindReferences(payload, formula.Name, kind.Pool, formula.Ordinal));
        foreach (int slot in candidates.OrderDescending())
        {
            if (slot >= count || part.Formulas.ElementAtOrDefault(slot) is not { Purpose: 6 or 8 } formula || References(formula).Any()) continue;
            var pool = NativeFieldPool.Locate(payload, TslvReader.ReadAll(payload))!;
            if (!pool.Consistent(kind)) throw new ArgumentException("The report's formula count does not match its formula fields.");
            payload = pool.Remove(kind, slot);
            removed.Add(slot);
        }
        if (removed.Count == 0) return payload;
        int shift = 0;
        for (int slot = 0; slot < count; slot++)
        {
            if (removed.Contains(slot)) { shift++; continue; }
            if (shift == 0) continue;
            var formula = part.Formulas[slot] ?? throw new ArgumentException("RptStudio cannot renumber a formula in this report.");
            NativeFieldPool.Renumber(payload, References(formula), slot - shift);
        }
        return payload;
    }

    private IEnumerable<int> StoredReferences(string reference)
    {
        foreach (int at in NativeFieldPool.FindStrings(part.Payload, reference)) yield return at;
        string token = "{" + reference + "}";
        var hits = NativeFieldPool.FindText(part.Payload, token).ToHashSet();
        if (hits.Count == 0) yield break;
        foreach (var formula in part.Formulas.Concat(part.CustomFunctions).OfType<NativeFormula>())
        {
            if (!formula.Text.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            int position = 0, offset = formula.TextStart;
            FormulaReferences.Rename(formula.Text, formula.Basic, reference, reference, (start, length) =>
            {
                int end = start + length;
                while (start < end)
                {
                    int at = formula.Text.IndexOf(token, start, end - start, StringComparison.OrdinalIgnoreCase);
                    if (at < 0) break;
                    offset += FormulaString.Encode(formula.Text[position..at]).Length;
                    hits.Remove(offset);
                    position = at;
                    start = at + token.Length;
                }
            });
        }
        foreach (int at in hits) yield return at;
    }

    private static string Describe(IEnumerable<Use> uses)
    {
        var list = uses.Select(u => u.Text).Distinct().ToArray();
        return list.Length == 0 ? "" : " Used by: " + string.Join(", ", list) + ".";
    }
}
