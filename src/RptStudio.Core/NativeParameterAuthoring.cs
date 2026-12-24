using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Parser.OleStorage;

namespace RptStudio.Core;

/// <summary>
/// Field Explorer parameter authoring for one report design: Create, Edit, Rename and Delete keep the tag-122 record,
/// the field-manager census, the PromptManager slots and the tag-365 table in step, as SP40 does.
/// </summary>
internal sealed class NativeParameterAuthoring
{
    internal sealed record Parameter(int Slot, TslvRecord Record, NativeParameterRecord? Native, NativePromptManager.Entry? Entry)
    {
        public ParameterDefinition? Definition { get; init; }
        public string? Problem { get; init; }
        public string Name { get; init; } = "";
        public int Id { get; init; }
    }

    internal ReportDefinitionPart Part { get; }
    internal NativePromptManager? Prompts { get; }
    internal IReadOnlyList<Parameter> Parameters { get; }
    /// <summary>Why parameters cannot be created or changed in this design, or null.</summary>
    internal string? Problem { get; }
    private readonly bool linkedChild;
    private readonly IReadOnlySet<int> linkedIds;

    private NativeParameterAuthoring(ReportDefinitionPart part, NativePromptManager? prompts, IReadOnlyList<Parameter> parameters, string? problem,
        bool linkedChild, IReadOnlySet<int> linkedIds) =>
        (Part, Prompts, Parameters, Problem, this.linkedChild, this.linkedIds) = (part, prompts, parameters, problem, linkedChild, linkedIds);

    internal static NativeParameterAuthoring Read(ReportDefinitionPart part, IReadOnlySet<int> linkedIds, bool child)
    {
        string? problem = null;
        var pool = NativeFieldPool.Locate(part.Payload, part.Records);
        if (pool == null) problem = "This report has no field list that RptStudio can update.";
        else if (!pool.Consistent(NativeFieldPool.Parameter)) problem = "The report's parameter count does not match its parameter fields.";
        var prompts = NativePromptManager.Read(part.Payload, part.Records, part.PromptManager, out string? promptProblem);
        problem ??= promptProblem;
        var records = pool?.Entries(NativeFieldPool.Parameter) ?? part.Records.Where(r => r.Tag == NativeParameterRecord.Tag).ToList();
        var parameters = records.Select((record, slot) => Describe(slot, record, prompts, problem, linkedIds, child)).ToArray();
        return new(part, prompts, parameters, problem, child, linkedIds);
    }

    private static Parameter Describe(int slot, TslvRecord record, NativePromptManager? prompts, string? scopeProblem, IReadOnlySet<int> linkedIds, bool child)
    {
        var native = NativeParameterRecord.Read(record);
        var name = native?.Name ?? NativeLinkParameter.Read(record)?.Name ?? "";
        var parameter = new Parameter(slot, record, native, null) { Name = name, Id = native?.Id ?? -1 };
        if (native == null) return parameter with { Problem = scopeProblem ?? "RptStudio cannot edit this parameter's stored format." };
        var entry = prompts?.Find(native.Link);
        var definition = native.Definition with { DefaultValue = entry?.DefaultValue(native.Type), ShowOnPanel = entry?.ShowOnPanel is { Length: > 0 } panel ? panel : "None" };
        parameter = parameter with { Entry = entry, Definition = definition };
        string? problem = scopeProblem;
        if (native.Source.Length > 0 || linkedIds.Contains(native.Id) || child && name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase))
            problem ??= "This parameter receives its value from a subreport link.";
        if (entry == null) problem ??= "The parameter has no prompt definition that RptStudio can edit.";
        else problem ??= entry.Problem ?? Agrees(definition, native, entry);
        return parameter with { Problem = problem };
    }

    // SP40 reads the prompt options from PromptManager slot 3 and the rest from tag 122 (probes d, e, f). Edit only when they agree.
    private static string? Agrees(ParameterDefinition definition, NativeParameterRecord native, NativePromptManager.Entry entry)
    {
        const string differ = "The report's two copies of this parameter differ. Open and save the report in SAP Crystal Reports first.";
        if (entry.ParameterType != definition.Type) return differ;
        var expected = NativePromptManager.PromptValues(definition, native.Nullable ? "true" : "false");
        bool limited = expected["HasRangeLimit"] == "true";
        foreach (var (field, value) in expected)
            if ((limited || field is not ("Min" or "Max")) && entry.Prompt.GetValueOrDefault(field) != value) return differ;
        var rows = definition.Values.Select(v => (NativePromptManager.ValueText(definition.Type, v.Value), v.Description ?? ""));
        return entry.Rows is { } stored && stored.SequenceEqual(rows) ? null : differ;
    }

    // ---- Uses ----------------------------------------------------------------------------------------------------

    /// <summary>A place that refers to a parameter. Rename rewrites formula fields, selection formulas and placed fields.</summary>
    internal sealed record Use(string Text, bool Formula, bool Placement, bool Renamable);

    // SP40 stores a dependency entry only for a formula that the report uses (probe u2: UsesTime), so the text counts too.
    private static bool Refers(NativeFormula formula, string reference) =>
        formula.Dependencies.Any(d => d.Name.Equals(reference, StringComparison.OrdinalIgnoreCase)) ||
        FormulaReferences.Mentions(formula.Text, formula.Basic, reference);

    /// <summary>Known places that refer to a parameter: formulas, conditions, placed fields and subreport links.</summary>
    internal IReadOnlyList<Use> Uses(string name)
    {
        string reference = "?" + name;
        var uses = new List<Use>();
        foreach (var formula in Part.Formulas.OfType<NativeFormula>().Where(f => Refers(f, reference)))
        {
            var locations = ConditionLocations(formula).ToArray();
            if (formula.Purpose == 6 || locations.Length > 0)
            {
                foreach (string location in locations.DefaultIfEmpty("Conditional formatting formula"))
                    uses.Add(new(location, true, false, false));
                continue;
            }
            uses.Add(new(formula.Purpose switch
            {
                0 => "Formula @" + formula.Name,
                1 => "Record selection formula",
                2 => "Group selection formula",
                23 => "Saved data selection formula",
                _ => "Formula " + formula.Name
            }, true, false, true));
        }
        int placed = Part.Controls.Count(c => reference.Equals(c.Reference, StringComparison.OrdinalIgnoreCase));
        if (placed > 0) uses.Add(new(placed == 1 ? "Placed on the report" : $"Placed on the report {placed} times", false, true, true));
        foreach (var (index, link) in Part.Records.Index())
            if (link.Tag == 262 && link.Data.Length > 6 && link.ReadMutf8String(2, out _) is { } source &&
                source.Equals(reference, StringComparison.OrdinalIgnoreCase))
            {
                var owner = Part.Controls.FirstOrDefault(c => c.Subdocument != null && c.Start < index && index < c.End);
                uses.Add(new(owner == null ? "Subreport link" : "Subreport link to " + owner.Name, false, false, false));
            }
        return uses;
    }

    private IEnumerable<string> ConditionLocations(NativeFormula formula)
    {
        foreach (var (control, condition) in Part.Conditions)
            if (condition == formula) yield return "Suppress formula of " + control.Name;
        foreach (var (control, rules) in Part.ObjectFormatRules)
            foreach (var rule in rules)
                if (rule.Formula == formula) yield return $"{rule.Label} formula of {control.Name}";
        foreach (var (section, rules) in Part.SectionFormatRules)
            foreach (var rule in rules)
                if (rule.Formula == formula) yield return $"{rule.Label} formula in section {section + 1}";
    }

    internal LayoutParameterDefinition Show(Parameter parameter)
    {
        var uses = Uses(parameter.Name);
        bool editable = parameter.Problem == null && parameter.Definition != null;
        bool referenced = uses.Any(u => !u.Placement);
        return new(parameter.Definition ?? new ParameterDefinition { Name = parameter.Name, Type = "String" }, editable, editable && uses.All(u => u.Renamable),
            editable && !referenced)
        {
            ReadOnlyReason = parameter.Problem,
            Restriction = uses.FirstOrDefault(u => !u.Renamable) is { } blocker
                ? (blocker.Formula ? "A conditional formula" : "A subreport link") + " uses this parameter and prevents Rename and Delete."
                : referenced ? "A formula uses this parameter and prevents Delete." : null,
            StoredDefaultsNotice = parameter.Definition?.DefaultValue == null && parameter.Entry is { DefaultTexts.Count: > 0 } entry
                ? (entry.DefaultTexts.All(t => t.Length > 0) ? "Stored defaults: " + string.Join(", ", entry.DefaultTexts) + ". "
                    : "This parameter has stored defaults that the editor cannot display. ") +
                  "Changing the type or entering a new default replaces the stored defaults."
                : null,
            Uses = uses.Select(u => u.Text).ToArray(),
            PlacedCount = Part.Controls.Count(c => ("?" + parameter.Name).Equals(c.Reference, StringComparison.OrdinalIgnoreCase))
        };
    }

    // ---- Writing -------------------------------------------------------------------------------------------------

    internal sealed record Result(byte[] Payload, byte[]? Prompts);

    private void Require()
    {
        if (Problem != null) throw new ArgumentException(Problem);
    }

    private Parameter Find(string? name)
    {
        var matches = Parameters.Where(p => p.Name.Equals(name, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1) throw new ArgumentException("Choose a parameter field of this report.");
        if (matches[0].Problem is { } problem) throw new ArgumentException(problem);
        return matches[0];
    }

    private void CheckUnique(string name, Parameter? self)
    {
        if (Parameters.Any(p => p != self && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The parameter field already exists.");
    }

    private byte[] WithTable(byte[] table)
    {
        var payload = (byte[])Part.Payload.Clone();
        var record = Prompts!.Table;
        for (int i = 0; i < 32; i++) payload[record.StreamOffset + 8 + i] = (byte)(table[i] ^ (NativePromptManager.TableTag & 0xff));
        return payload;
    }

    internal Result Create(ParameterDefinition definition, int id)
    {
        Require();
        var d = definition.Normalize();
        CheckUnique(d.Name, null);
        string link = "crobj://" + Guid.NewGuid().ToString("B").ToUpperInvariant();
        string group = "crobj://" + Guid.NewGuid().ToString("B").ToUpperInvariant();
        var record = NativeParameterRecord.Create(d, id, link);
        Prompts!.Add(d, link, group);
        var stream = Prompts.Write(out byte[] table);
        var payload = WithTable(table);
        payload = NativeFieldPool.Locate(payload, Part.Records)!.Append(NativeFieldPool.Parameter, record.Frame());
        return new(payload, stream);
    }

    /// <summary>The parameter a new subreport link feeds. It is never prompted.</summary>
    internal Result CreateLink(string name, string type, int id)
    {
        Require();
        CheckUnique(name, null);
        string link = "crobj://" + Guid.NewGuid().ToString("B").ToUpperInvariant();
        string group = "crobj://" + Guid.NewGuid().ToString("B").ToUpperInvariant();
        var record = NativeParameterRecord.CreateLink(name, type, id, link);
        Prompts!.Add(record.Definition, link, group, link: true);
        var stream = Prompts.Write(out byte[] table);
        var payload = WithTable(table);
        payload = NativeFieldPool.Locate(payload, Part.Records)!.Append(NativeFieldPool.Parameter, record.Frame());
        return new(payload, stream);
    }

    internal Result? Edit(string name, ParameterDefinition definition)
    {
        Require();
        var parameter = Find(name);
        var before = parameter.Definition!;
        var after = definition.Normalize();
        if (after.Name != before.Name) throw new ArgumentException("Use Rename to change the name of a parameter field.");
        if (after.SameAs(before)) return null;
        if (after.Type != before.Type && Uses(name).Any(u => !u.Placement))
            throw new ArgumentException("RptStudio cannot change the type of a parameter that formulas use.");
        if (after.Type != before.Type && Uses(name).Any(u => u.Placement))
            throw new ArgumentException("Delete the placed parameter fields before you change the parameter type.");
        var record = parameter.Native!.Edit(before, after);
        Prompts!.Update(parameter.Entry!, before, after);
        var stream = Prompts.Write(out byte[] table);
        var payload = WithTable(table);
        payload = NativeFieldPool.Locate(payload, Part.Records)!.Replace(parameter.Record, record.Frame());
        return new(payload, stream);
    }

    internal Result? Rename(string name, string newName)
    {
        Require();
        var parameter = Find(name);
        ParameterDefinition.ValidateName(newName ?? "");
        if (newName == name) return null;
        CheckUnique(newName!, parameter);
        var before = parameter.Definition!;
        var after = before with { Name = newName! };
        string oldReference = "?" + name, newReference = "?" + newName;
        var edits = new List<(int Start, int End, byte[] Bytes)>();
        var handled = new List<(int Start, int End)>();
        if (Uses(name).FirstOrDefault(u => !u.Renamable) is { } blocked)
            throw new ArgumentException($"RptStudio cannot rename this parameter. Used by: {blocked.Text}.");
        var formulas = Part.Formulas.OfType<NativeFormula>().Where(f => Refers(f, oldReference)).ToArray();
        var placements = Part.Controls.Where(c => oldReference.Equals(c.Reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        // Every stored copy of the reference, as a field name or in formula text, must be one that this rename rewrites.
        var strings = StoredReferences(oldReference);
        var payload = Part.Payload;
        foreach (var formula in formulas)
        {
            string text = FormulaReferences.Rename(formula.Text, formula.Basic, oldReference, newReference);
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
            var record = Part.Records[control.Start];
            if (record.Tag != 159 || control.GridId != null || Part.Payload[record.StreamOffset] != 0xf8 || record.Data.Length < 8 ||
                record.Data[0] != 0xf8 || record.Data[1] != 158)
                throw new ArgumentException("RptStudio cannot rename a parameter that is placed in this kind of object.");
            int binding = 8 + BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(4));
            int size = BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(binding));
            byte[] data = [.. record.Data.AsSpan(0, binding), .. NativeParameterRecord.String(newReference), .. record.Data.AsSpan(binding + 4 + size)];
            int end = record.StreamOffset + 8 + record.Data.Length;
            edits.Add((record.StreamOffset, end, NativeFieldPool.Frame(159, record.Schema, data)));
            handled.Add((record.StreamOffset, end));
        }
        if (strings.Any(at => !handled.Any(h => at >= h.Start && at < h.End)))
            throw new ArgumentException("RptStudio cannot rename this parameter: another report object refers to it.");
        var native = parameter.Native!.Edit(before, after);
        edits.Add((parameter.Record.StreamOffset, NativeFieldPool.EndOf(Part.Records, parameter.Record), native.Frame()));
        Prompts!.Update(parameter.Entry!, before, after);
        var stream = Prompts.Write(out byte[] table);
        payload = NativeFieldPool.Splice(WithTable(table), edits);
        return new(payload, stream);
    }

    // Keep the payload-wide guard for unrecognized objects and dependency entries. Only the exact
    // text spans the formula scanner skipped as comments or literals are safe to leave untouched.
    private IEnumerable<int> StoredReferences(string reference)
    {
        foreach (int at in NativeFieldPool.FindStrings(Part.Payload, reference)) yield return at;
        string token = "{" + reference + "}";
        var hits = NativeFieldPool.FindText(Part.Payload, token).ToHashSet();
        if (hits.Count == 0) yield break;
        foreach (var formula in Part.Formulas.Concat(Part.CustomFunctions).OfType<NativeFormula>())
        {
            if (!formula.Text.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            int position = 0, offset = formula.TextStart;
            FormulaReferences.Rename(formula.Text, formula.Basic, reference, reference, (start, length) =>
            {
                // Formula text uses modified UTF-8. Even a supplementary character before a hit
                // must advance the offset by the number of bytes in the original record.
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

    /// <summary>Delete a parameter that nothing refers to any more; later parameters move down one slot.</summary>
    internal Result Delete(string name, IEnumerable<int>? removedHooks = null)
    {
        Require();
        var parameter = Find(name);
        var uses = Uses(name);
        if (uses.Count > 0) throw new ArgumentException("Field is in use." + Describe(uses));
        if (StoredReferences("?" + name).Any())
            throw new ArgumentException("Field is in use. Another report object refers to this parameter.");
        var entry = parameter.Entry!;
        Prompts!.Remove(entry.Id, entry.GroupId);
        var stream = Prompts.Write(out byte[] table);
        var payload = WithTable(table);
        payload = NativeFieldPool.Locate(payload, Part.Records)!.Remove(NativeFieldPool.Parameter, parameter.Slot);
        var later = Parameters.Where(p => p.Slot > parameter.Slot).Select(p => ("?" + p.Name, p.Slot)).ToArray();
        foreach (var (reference, slot) in later)
            NativeFieldPool.Renumber(payload, NativeFieldPool.FindReferences(payload, reference, NativeFieldPool.Parameter.Pool, slot), slot - 1);
        if (removedHooks != null) payload = RemoveConditions(payload, removedHooks);
        return new(payload, stream);
    }

    // A placement stores the formula slot twice. Formatting hooks store it once and may omit
    // the @ prefix. Use the original ordinals until all obsolete records have been removed.
    private byte[] RemoveConditions(byte[] payload, IEnumerable<int> removedHooks)
    {
        var kind = NativeFieldPool.Formula;
        int count = NativeFieldPool.Locate(Part.Payload, Part.Records)!.Count(kind);
        var removed = new HashSet<int>();
        IEnumerable<NativeFieldPool.Reference> References(NativeFormula formula) =>
            NativeFieldPool.FindReferences(payload, "@" + formula.Name, kind.Pool, formula.Ordinal)
                .Concat(NativeFieldPool.FindReferences(payload, formula.Name, kind.Pool, formula.Ordinal));
        foreach (int slot in removedHooks.OrderDescending())
        {
            if (slot >= count || Part.Formulas.ElementAtOrDefault(slot) is not { Purpose: 6 } formula || References(formula).Any()) continue;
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
            var formula = Part.Formulas[slot] ?? throw new ArgumentException("RptStudio cannot renumber a formula in this report.");
            NativeFieldPool.Renumber(payload, References(formula), slot - shift);
        }
        return payload;
    }

    // ---- IDs -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// SP40 numbers parameters across the main report and its subreports; saved values (ReportParametersStream) are keyed by
    /// that number. A new parameter takes one more than any number in use.
    /// </summary>
    internal static int NextId(ReportDefinitionPart root, byte[] file)
    {
        var ids = ParameterIds(root, file);
        int max = ids.Count == 0 ? -1 : ids.Max();
        if (max >= ushort.MaxValue) throw new ArgumentException("The report has no free parameter number.");
        return max + 1;
    }

    internal static HashSet<int> ParameterIds(ReportDefinitionPart root, byte[] file)
    {
        var ids = new HashSet<int>();
        foreach (var record in root.Parts().SelectMany(p => p.Records).Where(r => r.Tag == NativeParameterRecord.Tag))
            if (record.Data.Length >= 10 && record.Data[0] == 0xf8 && record.Data[1] == 113)
            {
                int at = 8 + BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(4));
                if (at >= 8 && at <= record.Data.Length - 2) ids.Add(BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(at)));
            }
        try
        {
            using var ole = OleReader.Open(new MemoryStream(file, writable: false));
            int budget = ContentsCodec.MaxPayloadSize;
            foreach (string stream in ole.ListStreamNames().Where(n => n.StartsWith("ReportParametersStream ", StringComparison.Ordinal)))
                foreach (var saved in TslvReader.ReadAll(ContentsCodec.Decode(ole.ReadStream(stream), ref budget)).Where(r => r.Tag == 49 && r.Data.Length >= 4))
                {
                    int id = saved.ReadInt32BE(0);
                    if (id >= 0) ids.Add(id);
                }
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
        {
            // Saved values that cannot be read do not limit the choice.
        }
        return ids;
    }

    /// <summary>Engine IDs of subreport parameters that a placement in any design links to (tag 262).</summary>
    internal static HashSet<int> LinkedIds(ReportDefinitionPart root) =>
        root.Parts().SelectMany(p => p.Records).Where(r => r.Tag == 262 && r.Data.Length >= 2)
            .Select(r => (int)BinaryPrimitives.ReadUInt16BigEndian(r.Data)).ToHashSet();
}

/// <summary>Rewrites <c>{?Name}</c> field references in formula text outside string literals and comments.</summary>
internal static class FormulaReferences
{
    internal static string Rename(string text, bool basic, string oldReference, string newReference, Action<int, int>? skipped = null) =>
        Rename(text, basic, reference => reference.Equals(oldReference, StringComparison.OrdinalIgnoreCase) ? newReference : null, skipped);

    /// <summary>Asks for the new name of every field reference, null to keep it.</summary>
    internal static string Rename(string text, bool basic, Func<string, string?> rename, Action<int, int>? skipped = null)
    {
        var result = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '"' || !basic && c == '\'')
            {
                int j = i + 1;
                while (j < text.Length)
                {
                    if (text[j] != c) { j++; continue; }
                    if (j + 1 < text.Length && text[j + 1] == c) { j += 2; continue; }
                    j++;
                    break;
                }
                skipped?.Invoke(i, j - i);
                result.Append(text, i, j - i);
                i = j;
                continue;
            }
            if (!basic && c == '/' && i + 1 < text.Length && text[i + 1] == '/' || basic && (c == '\'' || IsRem(text, i)))
            {
                int j = LineEnd(text, i);
                // In Basic, a space and an underscore at the end of a line continue it, also in a comment.
                while (basic && j < text.Length && text.AsSpan(i, j - i).TrimEnd(" \t") is [.., ' ' or '\t', '_'])
                    j = LineEnd(text, text.AsSpan(j).StartsWith("\r\n") ? j + 2 : j + 1);
                skipped?.Invoke(i, j - i);
                result.Append(text, i, j - i);
                i = j;
                continue;
            }
            if (c == '{')
            {
                int j = text.IndexOf('}', i + 1);
                if (j < 0) { result.Append(text, i, text.Length - i); break; }
                result.Append(rename(text[(i + 1)..j]) is { } renamed ? "{" + renamed + "}" : text[i..(j + 1)]);
                i = j + 1;
                continue;
            }
            result.Append(c);
            i++;
        }
        return result.ToString();
    }

    /// <summary>True when the formula text refers to the field outside string literals and comments.</summary>
    internal static bool Mentions(string text, bool basic, string reference) =>
        text.Contains("{" + reference + "}", StringComparison.OrdinalIgnoreCase) && Rename(text, basic, reference, "\u0001") != text;

    private static int LineEnd(string text, int from) => text.IndexOfAny(['\r', '\n'], from) is >= 0 and var at ? at : text.Length;

    private static bool IsRem(string text, int at)
    {
        if (at + 3 > text.Length || !text.AsSpan(at, 3).Equals("rem", StringComparison.OrdinalIgnoreCase)) return false;
        if (at + 3 < text.Length && (char.IsAsciiLetterOrDigit(text[at + 3]) || text[at + 3] == '_')) return false;
        // It starts a statement: at the start of a line or after a colon.
        for (int k = at - 1; k >= 0 && text[k] is not ('\n' or ':'); k--)
            if (!char.IsWhiteSpace(text[k])) return false;
        return true;
    }

    /// <summary>The renamed text must parse and refer to the same fields, with only the renamed one changed.</summary>
    internal static void Check(NativeFormula formula, string text, string oldReference, string newReference)
    {
        var checks = FormulaEngine.CheckFormulas([new(text, formula.Basic), new(formula.Text, formula.Basic)]);
        static IEnumerable<string> Names(FormulaEngine.Check check) => check.References.Select(r => (r.Summary ?? "") + "|" + r.Name.ToLowerInvariant()).Order();
        var expected = checks[1].References.Select(r => (r.Summary ?? "") + "|" +
            (r.Name.Equals(oldReference, StringComparison.OrdinalIgnoreCase) ? newReference : r.Name).ToLowerInvariant()).Order();
        // A formula that the preview engine cannot read keeps the scanner's result; otherwise the engine confirms it.
        if (checks[1].Error == null && (checks[0].Error != null || !Names(checks[0]).SequenceEqual(expected)) || text == formula.Text)
            throw new ArgumentException($"RptStudio cannot rename the parameter in the formula {formula.Name}.");
    }
}
