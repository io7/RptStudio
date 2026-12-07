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
            uses.Add(new(formula.Purpose switch
            {
                0 => "Formula @" + formula.Name,
                1 => "Record selection formula",
                2 => "Group selection formula",
                23 => "Saved data selection formula",
                _ => "Formula " + formula.Name
            }, true, false, true));
        if (Part.Conditions.Values.Any(f => Refers(f, reference)) || Part.AllFormatRules().Any(r => Refers(r.Formula, reference)))
            uses.Add(new("Conditional formatting formula", true, false, false));
        int placed = Part.Controls.Count(c => reference.Equals(c.Reference, StringComparison.OrdinalIgnoreCase));
        if (placed > 0) uses.Add(new(placed == 1 ? "Placed on the report" : $"Placed on the report {placed} times", false, true, true));
        foreach (var link in Part.Records.Where(r => r.Tag == 262 && r.Data.Length > 6))
            if (link.ReadMutf8String(2, out _) is { } source && source.Equals(reference, StringComparison.OrdinalIgnoreCase))
            {
                uses.Add(new("Subreport link", false, false, false));
                break;
            }
        return uses;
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
            throw new ArgumentException($"RptStudio cannot rename this parameter: it is used by a {blocked.Text.ToLowerInvariant()}.");
        var formulas = Part.Formulas.OfType<NativeFormula>().Where(f => Refers(f, oldReference)).ToArray();
        var placements = Part.Controls.Where(c => oldReference.Equals(c.Reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        // Every stored copy of the reference, as a field name or in formula text, must be one that this rename rewrites.
        var strings = NativeFieldPool.FindStrings(Part.Payload, oldReference).Concat(NativeFieldPool.FindText(Part.Payload, "{" + oldReference + "}"));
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

    private static string Describe(IEnumerable<Use> uses)
    {
        var list = uses.Select(u => u.Text).Distinct().ToArray();
        return list.Length == 0 ? "" : " Used by: " + string.Join(", ", list) + ".";
    }

    /// <summary>Delete a parameter that nothing refers to any more; later parameters move down one slot.</summary>
    internal Result Delete(string name)
    {
        Require();
        var parameter = Find(name);
        var uses = Uses(name);
        if (uses.Count > 0 || NativeFieldPool.FindStrings(Part.Payload, "?" + name).Count > 0 ||
            NativeFieldPool.FindText(Part.Payload, "{?" + name + "}").Count > 0)
            throw new ArgumentException("Field is in use." + Describe(uses));
        var entry = parameter.Entry!;
        Prompts!.Remove(entry.Id, entry.GroupId);
        var stream = Prompts.Write(out byte[] table);
        var payload = WithTable(table);
        payload = NativeFieldPool.Locate(payload, Part.Records)!.Remove(NativeFieldPool.Parameter, parameter.Slot);
        var later = Parameters.Where(p => p.Slot > parameter.Slot).Select(p => ("?" + p.Name, p.Slot)).ToArray();
        foreach (var (reference, slot) in later)
            NativeFieldPool.Renumber(payload, NativeFieldPool.FindReferences(payload, reference, NativeFieldPool.Parameter.Pool, slot), slot - 1);
        return new(payload, stream);
    }

    // ---- IDs -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// SP40 numbers parameters across the main report and its subreports; saved values (ReportParametersStream) are keyed by
    /// that number. A new parameter takes one more than any number in use.
    /// </summary>
    internal static int NextId(ReportDefinitionPart root, byte[] file)
    {
        int max = -1;
        foreach (var record in root.Parts().SelectMany(p => p.Records).Where(r => r.Tag == NativeParameterRecord.Tag))
            if (record.Data.Length >= 10 && record.Data[0] == 0xf8 && record.Data[1] == 113)
            {
                int at = 8 + BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(4));
                if (at >= 8 && at + 2 <= record.Data.Length) max = Math.Max(max, BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(at)));
            }
        try
        {
            using var ole = OleReader.Open(new MemoryStream(file, writable: false));
            int budget = ContentsCodec.MaxPayloadSize;
            foreach (string stream in ole.ListStreamNames().Where(n => n.StartsWith("ReportParametersStream ", StringComparison.Ordinal)))
                foreach (var saved in TslvReader.ReadAll(ContentsCodec.Decode(ole.ReadStream(stream), ref budget)).Where(r => r.Tag == 49 && r.Data.Length >= 4))
                    max = Math.Max(max, saved.ReadInt32BE(0));
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
        {
            // Saved values that cannot be read do not limit the choice.
        }
        if (max + 1 > ushort.MaxValue) throw new ArgumentException("The report has no free parameter number.");
        return max + 1;
    }

    /// <summary>Engine IDs of subreport parameters that a placement in any design links to (tag 262).</summary>
    internal static HashSet<int> LinkedIds(ReportDefinitionPart root) =>
        root.Parts().SelectMany(p => p.Records).Where(r => r.Tag == 262 && r.Data.Length >= 2)
            .Select(r => (int)BinaryPrimitives.ReadUInt16BigEndian(r.Data)).ToHashSet();
}

/// <summary>Rewrites <c>{?Name}</c> field references in formula text outside string literals and comments.</summary>
internal static class FormulaReferences
{
    internal static string Rename(string text, bool basic, string oldReference, string newReference)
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
                result.Append(text, i, j - i);
                i = j;
                continue;
            }
            if (!basic && c == '/' && i + 1 < text.Length && text[i + 1] == '/' || basic && (c == '\'' || IsRem(text, i)))
            {
                int j = text.IndexOf('\n', i);
                if (j < 0) j = text.Length;
                result.Append(text, i, j - i);
                i = j;
                continue;
            }
            if (c == '{')
            {
                int j = text.IndexOf('}', i + 1);
                if (j < 0) { result.Append(text, i, text.Length - i); break; }
                bool match = text.AsSpan(i + 1, j - i - 1).Equals(oldReference, StringComparison.OrdinalIgnoreCase);
                result.Append(match ? "{" + newReference + "}" : text[i..(j + 1)]);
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

    private static bool IsRem(string text, int at)
    {
        if (at + 3 > text.Length || !text.AsSpan(at, 3).Equals("rem", StringComparison.OrdinalIgnoreCase)) return false;
        if (at + 3 < text.Length && !char.IsWhiteSpace(text[at + 3])) return false;
        for (int k = at - 1; k >= 0 && text[k] != '\n'; k--)
            if (!char.IsWhiteSpace(text[k]) && text[k] != ':') return false;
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
