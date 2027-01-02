namespace RptStudio.Core;

public sealed partial class ReportDocument
{
    /// <summary>Give an existing group another order. An edit that changes nothing returns the original bytes.</summary>
    public byte[] SetGroupOrder(GroupOrderChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (part, layout) = WritableScope(change.Scope);
        var group = layout.Groups.FirstOrDefault(g => g.Id == change.Group);
        if (change.Order == "Unranked")
        {
            if (change.Details != null || group is not { CanRemoveRank: true } ||
                !part.GroupRankSorts.TryGetValue(group.Id, out var removal))
                throw new ArgumentException("Choose a removable ranking and omit the order details.");
            return WriteContents(part, ContentsCodec.Encode(removal.Write(part.Payload, 0, false), part.Envelope));
        }
        if (change.Order is "Top" or "Bottom")
        {
            if (change.Details is not { RankCount: int count, Named: null, Others: null, OthersName: null, Formula: null, Syntax: null }
                || count is < 1 or > short.MaxValue)
                throw new ArgumentException("A Top N or Bottom N takes only a count from 1 to 32767.");
            bool bottom = change.Order == "Bottom";
            byte[]? payload;
            if (group?.EditableRankCount != null && part.GroupRanks.TryGetValue(group.Id, out var rank))
                payload = rank.Write(part.Payload, count, bottom);
            else if (group?.RankField != null && part.GroupRankSorts.TryGetValue(group.Id, out var creation))
                payload = creation.Write(part.Payload, count, bottom);
            else throw new ArgumentException("Choose a group that supports Top N or Bottom N.");
            return payload == null ? (byte[])original.Clone() : WriteContents(part, ContentsCodec.Encode(payload, part.Envelope));
        }
        if (change.Details?.RankCount != null)
            throw new ArgumentException("Only a Top N or Bottom N takes a rank count.");
        if (group is not { CanSetOrder: true } || !part.GroupOrderRecords.TryGetValue(group.Id, out var stored))
            throw new ArgumentException("Choose a report group whose order RptStudio can change.");
        if (change.Details != null && change.Order is "Ascending" or "Descending")
            throw new ArgumentException("An ascending or descending order has no named groups and no formula.");
        return change.Order switch
        {
            "Ascending" or "Descending" => SetPlainOrder(part, group, stored, change.Order),
            "Specified" => SetSpecifiedOrder(part, group, stored, change.Details ?? new()),
            "Formula" => SetOrderFormula(part, group, stored, change.Details ?? new()),
            _ => throw new ArgumentException("Choose ascending, descending or specified order, or a formula.")
        };
    }

    private byte[] SetPlainOrder(ReportDefinitionPart part, LayoutGroup group, (int Record, NativeGroupCondition Condition, int? SortOffset) stored, string order)
    {
        if (group.Order == order) return (byte[])original.Clone();
        byte direction = order == "Descending" ? (byte)1 : (byte)0;
        return RetireOrderFormula(part, stored.Condition, WriteOrder(part, stored, direction, null, null, null));
    }

    private byte[] SetSpecifiedOrder(ReportDefinitionPart part, LayoutGroup group, (int Record, NativeGroupCondition Condition, int? SortOffset) stored, GroupOrderDetails request)
    {
        string field = stored.Condition.Field;
        if (group.NamedGroupOperators == null || NativeGroupOrder.Kind(part, field) is not { } kind)
            throw new ArgumentException($"RptStudio cannot store a specified order for {{{field}}} yet. Choose a group on a text or number field.");
        if (request.Formula != null || request.Syntax != null) throw new ArgumentException("A specified order has named groups, not a formula.");
        if (request.Named is not { Count: > 0 and <= ushort.MaxValue } named) throw new ArgumentException("Add at least one named group.");
        // A web page sends a line feed for each line break.
        static NamedGroup Lines(NamedGroup g) => g.Operator == "Formula" ? g with { Value = NativeFormula.NormalizeLineBreaks(g.Value ?? "") } : g;
        named = named.Select(Lines).ToArray();
        var before = group.OrderDetails is { Named: { } old } details ? details with { Named = old.Select(Lines).ToArray() } : null;
        if (before != null && before.Others == request.Others && (request.Others != "Together" || before.OthersName == request.OthersName) &&
            before.Named!.SequenceEqual(named)) return (byte[])original.Clone();
        if (request.Others == "Discard")
            throw new ArgumentException("RptStudio prints a report that discards all other records, but cannot store this choice yet.");
        if (request.Others is not ("Together" or "Separate")) throw new ArgumentException("Choose what happens to the records of no named group.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Name(string? text, string missing)
        {
            string name = (text ?? "").Trim();
            if (name.Length == 0) throw new ArgumentException(missing);
            if (name.Length > 254 || name.Any(char.IsControl) || !FormulaString.Supported(name))
                throw new ArgumentException("Use a group name of up to 254 characters without line breaks.");
            return names.Add(name) ? name : throw new ArgumentException($"Two groups have the name \"{name}\". Give each group its own name.");
        }
        var groups = named.Select((g, i) =>
        {
            // A group without a name takes its only value, as a list of values does in Crystal.
            string? name = string.IsNullOrWhiteSpace(g.Name) && g.Operator == "Equal" ? g.Value : g.Name;
            return g with { Name = Name(name, $"Enter a name for group {i + 1}.") };
        }).ToArray();
        string? others = request.Others == "Together" ? Name(request.OthersName, "Enter a name for the group with all other records.") : null;
        // A condition that did not change keeps its stored text.
        var kept = before?.Named!.Zip(before.Conditions!).GroupBy(p => p.First with { Name = "" }).ToDictionary(g => g.Key, g => g.First().Second);
        var conditions = groups.Select(g => kept?.GetValueOrDefault(g with { Name = "" }) ?? NamedGroupConditions.Format(g, field, kind)).ToArray();
        CheckNamedGroups(part, field, groups, conditions);
        string text = NativeGroupCondition.OrderText(field, request.Others, conditions);
        if (!FormulaString.Supported(text)) throw new ArgumentException("The named groups are too long for one report formula. Use fewer groups or shorter conditions.");
        var records = groups.Select((g, i) => (g.Name, conditions[i])).ToArray();
        return RetireOrderFormula(part, stored.Condition, WriteOrder(part, stored, 3, others, (request.Others, records, text), null));
    }

    // Each condition becomes one expression in the generated order formula, whose only stored reference is the group's field.
    private static void CheckNamedGroups(ReportDefinitionPart part, string field, NamedGroup[] groups, string[] conditions)
    {
        var sources = conditions.Select(c => new ReportFormula("(" + c + "\r\n)")).ToArray();
        var checks = FormulaEvaluationTime.CheckAll(part, sources);
        for (int i = 0; i < checks.Length; i++)
        {
            string name = groups[i].Name;
            if (checks[i].Error is { } error) throw new ArgumentException($"The condition of the group \"{name}\" is not valid: {error.TrimEnd('.')}.");
            if (checks[i].ResultKind != 3) throw new ArgumentException($"The condition of the group \"{name}\" must give True or False.");
            if (checks[i].References.Any(r => !r.Name.Equals(field, StringComparison.OrdinalIgnoreCase) || r.Summary != null || r.After) ||
                checks[i].Identifiers.Any(NativeFormula.SpecialFields.Contains) || checks[i].Calls.Any(c => ReportScripts.Functions(part).ContainsKey(c)) ||
                checks[i].Variables.Count > 0 || FormulaEvaluationTime.Unavailable(part, sources[i], checks[i] with { References = [] }, FormulaEvaluationTime.Allow.None) != null)
                throw new ArgumentException($"The condition of the group \"{name}\" can use only {{{field}}}.");
        }
    }

    private byte[] SetOrderFormula(ReportDefinitionPart part, LayoutGroup group, (int Record, NativeGroupCondition Condition, int? SortOffset) stored, GroupOrderDetails request)
    {
        if (request.Named != null || request.Others != null || request.OthersName != null)
            throw new ArgumentException("An order by formula has a formula, not named groups.");
        string syntax = request.Syntax ?? "Crystal", text = NativeFormula.NormalizeLineBreaks(request.Formula ?? "");
        if (group.OrderDetails?.Formula is { } before && NativeFormula.NormalizeLineBreaks(before) == text && group.OrderDetails.Syntax == syntax)
            return (byte[])original.Clone();
        CheckOrderFormula(part, text, syntax);
        var formula = new ScriptChange(part.Scope, NativeGroupCondition.SortFormulaName, syntax, "Number", text) { Ordinal = stored.Condition.SortFormulaSlot };
        // A new formula takes the next slot, and the references of the stored ones stay.
        int slot = stored.Condition.SortFormulaSlot ?? ReportScripts.Pool(part)?.Count ?? throw new ArgumentException("This native field manager cannot accept new formulas.");
        byte[] contents = ReportScripts.Write(part, formula, root: rootPart, purpose: NativeGroupCondition.SortFormulaPurpose);
        if (stored.Condition.SortFormulaSlot != null) return WriteContents(part, contents);
        var current = Open(WriteContents(part, contents));
        var (updated, _) = current.WritableScope(part.Scope);
        // A formula replaces the direction, which Crystal keeps as it was. A specified order leaves none.
        byte direction = stored.Condition.Direction == 3 ? (byte)0 : stored.Condition.Direction;
        if (!updated.GroupOrderRecords.TryGetValue(group.Id, out var target)) throw new InvalidDataException("The group could not be found after its formula was added.");
        return current.WriteContents(updated, ContentsCodec.Encode(WriteOrder(updated, target, direction, null, null, slot), updated.Envelope));
    }

    private static void CheckOrderFormula(ReportDefinitionPart part, string text, string syntax)
    {
        if (syntax is not ("Crystal" or "Basic")) throw new ArgumentException("Choose Crystal or Basic syntax for the group order formula.");
        if (string.IsNullOrWhiteSpace(text) || NativeFormula.IsCommentsOnly(text, syntax == "Basic")) throw new ArgumentException("Enter the group order formula.");
        var formula = new ReportFormula(text, syntax == "Basic");
        var check = FormulaEvaluationTime.CheckAll(part, [formula])[0];
        if (check.Error is { } error) throw new ArgumentException($"The group order formula is not valid: {error.TrimEnd('.')}.");
        if (check.ResultKind is not (0 or 1))
            throw new ArgumentException("The group order formula must give crAscendingOrder, crDescendingOrder or crOriginalOrder.");
        if (GroupOrderFormula.RecordValue(part, formula, check) is { } value)
            throw new ArgumentException($"The group order formula cannot use {value}. The order is decided once, before the groups print. Use parameters and constants.");
    }

    // The condition, its named groups and the generated order formula belong together, so they are written in one pass.
    private static byte[] WriteOrder(ReportDefinitionPart part, (int Record, NativeGroupCondition Condition, int? SortOffset) stored, byte direction, string? othersName,
        (string Others, IReadOnlyList<(string Name, string Condition)> Groups, string Text)? named, int? sortFormulaSlot)
    {
        var condition = stored.Condition;
        var order = part.Formulas[condition.OrderSlot]!;
        int next = stored.Record + 1 + Math.Max(0, NativeGroupCondition.NamedRecords(part.Records, stored.Record, out _, out _));
        byte[] formula = named is var (_, _, text)
            ? NativeGroupRecords.OrderFormula(condition.Field, condition.Pool, condition.Slot, order.Name, text,
                comparesText: NativeGroupOrder.Kind(part, condition.Field) == NamedGroupConditions.ValueKind.Text)
            : NativeGroupRecords.OrderFormula(new(condition.Field, condition.Pool, condition.Slot, 0, 0), order.Name);
        // An ordinary group that gets a formula keeps its generated order formula as it is.
        bool keep = named == null && !condition.HasNamedGroups;
        // Once ascending or descending, the record sort on the group's field has the same direction, as in an inserted group.
        int? sort = named == null && sortFormulaSlot == null ? stored.SortOffset : null;
        byte[] payload = NativeFieldPool.Splice(part.Payload,
        [
            ..sort is int at ? new[] { (at, at + 1, new[] { (byte)(41 ^ direction) }) } : [],
            (order.Wrapper.StreamOffset, order.End, keep ? part.Payload[order.Wrapper.StreamOffset..order.End] : formula),
            (condition.Record.StreamOffset, part.Records[next].StreamOffset,
                [..condition.Write(direction, othersName, named != null, sortFormulaSlot), ..named is var (others, groups, _) ? NativeGroupCondition.WriteNamed(others, groups) : []])
        ]);
        if (payload.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The named groups exceed the report design size limit.");
        TextRecord.ValidateFrames(payload);
        return payload;
    }

    // The formula of the earlier order is removed once the group no longer names it.
    private byte[] RetireOrderFormula(ReportDefinitionPart part, NativeGroupCondition condition, byte[] payload)
    {
        byte[] report = WriteContents(part, ContentsCodec.Encode(payload, part.Envelope));
        if (condition.SortFormulaSlot is not int slot) return report;
        var current = Open(report);
        var (updated, layout) = current.WritableScope(part.Scope);
        var fields = NativeRunningTotalAuthoring.Read(updated, layout, layout.RunningTotalOptions, layout.RunningTotalDefinitions, layout.RunningTotals, layout.Groups);
        return current.WriteContents(updated, ContentsCodec.Encode(fields.RetireConditions([slot], current.rootPart), updated.Envelope));
    }
}

/// <summary>What a group's order formula reads. Its answer holds for the whole report, so it can use parameters and
/// constants, also through formula fields, but no value that changes from record to record.</summary>
internal static class GroupOrderFormula
{
    internal static string? RecordValue(ReportDefinitionPart part, ReportFormula formula, FormulaEngine.Check check)
    {
        if (FormulaEvaluationTime.Unavailable(part, formula, check, FormulaEvaluationTime.Allow.None) is { } value) return value;
        var fields = RunningTotalFormulas.Named(part);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string? Name, FormulaEngine.Check Check)>([(null, check)]);
        while (pending.TryDequeue(out var item))
        {
            string by = item.Name == null ? "" : $"{{@{item.Name}}}, which reads ";
            if (item.Check.Identifiers.FirstOrDefault(i => RecordSpecials.Contains(i)) is { } special) return by + special;
            foreach (var reference in item.Check.References)
            {
                if (reference.Name.StartsWith('?')) continue;
                if (!reference.Name.StartsWith('@')) return $"{by}{{{reference.Name}}}";
                if (visited.Add(reference.Name) && fields.TryGetValue(reference.Name[1..], out var field))
                    pending.Enqueue((field.Name, FormulaEvaluationTime.CheckAll(part, [field.Expression])[0]));
            }
        }
        return null;
    }

    private static readonly HashSet<string> RecordSpecials = new(StringComparer.OrdinalIgnoreCase)
        { "recordnumber", "groupnumber", "onfirstrecord", "onlastrecord", "drilldowngrouplevel", "rowcounter", "inrepeatedgroupheader" };
}
