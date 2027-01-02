using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

public sealed record LayoutScript(int Ordinal, string Name, string Kind, string Syntax, string ResultType, string Text)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? DefaultValuesForNulls { get; init; }
}
public sealed record ScriptChange(string Scope, string Name, string Syntax, string ResultType, string Text)
{
    // An ordinal distinguishes different controls' formatting formulas with the same native name.
    public int? Ordinal { get; init; }
    public string Kind { get; init; } = "Formula field";
    public bool? DefaultValuesForNulls { get; init; }
}

internal static class ReportScripts
{
    internal sealed record FormulaPool(int Count, int CountAt, int InsertAt, int FunctionCount, int FunctionsAt);
    internal sealed record Prepared(NativeFormula? Original, string Name, string Text, bool Basic,
        (byte Code, int Width, int Bytes) Type, IReadOnlyList<FormulaDependency> Dependencies,
        IReadOnlyList<byte[]> Declarations, int LastDatabaseSlot, int? Parameters, IReadOnlyList<FormulaEngine.Variable> NewVariables)
    {
        internal bool ChangesOnlyNullTreatment { get; init; }
        internal IReadOnlyList<Retyped> Readers { get; init; } = [];
    }
    /// <summary>A formula field whose result type follows from the edited script.</summary>
    internal sealed record Retyped(NativeFormula Formula, (byte Code, int Width, int Bytes) Type);
    private static readonly string[] Types = ["", "Number", "Currency", "Boolean", "Date", "Time", "DateTime", "String"];

    internal static FormulaPool? Pool(ReportDefinitionPart part)
    {
        var records = part.Records;
        int start = records.FindIndex(r => r.Tag == 111), end = records.FindIndex(r => r.Tag == 112);
        if (start < 0 || end <= start || records.Count(r => r.Tag == 111) != 1 || records.Count(r => r.Tag == 112) != 1) return null;
        var head = records[start];
        if (head.Schema != 0x700 || part.Payload[head.StreamOffset] != 0xf8 ||
            !NativeDatabaseFields.Nested(head.Data, 110, out var counts) || counts.Length != 20) return null;
        int db = BinaryPrimitives.ReadUInt16BigEndian(counts.AsSpan(2)), count = BinaryPrimitives.ReadUInt16BigEndian(counts.AsSpan(4));
        int next = start + 1 + db + count;
        if (next > end || count == ushort.MaxValue ||
            records.Skip(start + 1).Take(db).Any(r => r.Tag != 115) ||
            records.Skip(start + 1 + db).Take(count).Any(r => r.Tag != 119) ||
            records.Skip(next).Take(end - next).Any(r => r.Tag == 119)) return null;
        int functions = BinaryPrimitives.ReadUInt16BigEndian(counts.AsSpan(18));
        int functionAt = end - functions;
        if (functionAt < next || records.Skip(functionAt).Take(functions).Any(r => r.Tag != 335) ||
            records.Skip(start + 1).Take(functionAt - start - 1).Any(r => r.Tag == 335)) return null;
        return new(count, head.StreamOffset + 20, records[next].StreamOffset, functions, records[end].StreamOffset);
    }

    internal static int ResultKind(byte native) => native switch {
        <= 6 => 1, 7 => 2, 8 => 3, 9 => 4, 10 => 5, 15 => 6, 11 => 7, _ => 0 };

    private static string? Kind(NativeFormula formula) => formula.Purpose switch
    {
        0 => "Formula field", 1 => "Record selection", 2 => "Group selection", 6 => "Formatting",
        23 => "Saved data selection", _ => null
    };

    internal static Dictionary<string, ReportFormula> Functions(ReportDefinitionPart part) => part.CustomFunctions.OfType<NativeFormula>()
        .Where(f => f.Purpose == 11).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
        .ToDictionary(g => g.Key, g => new ReportFormula(g.First().Text, g.First().Basic), StringComparer.OrdinalIgnoreCase);

    internal static LayoutScript[] Describe(ReportDefinitionPart part) => part.Formulas.OfType<NativeFormula>()
        .Where(f => Kind(f) != null && ResultKind(f.ResultCode) != 0 && (f.Purpose != 6 || f.Text.Length > 0))
        .Select(f => new LayoutScript(f.Ordinal, f.Name, Kind(f)!, f.Basic ? "Basic" : "Crystal", Types[ResultKind(f.ResultCode)], f.Text)
            { DefaultValuesForNulls = f.Purpose is 0 or 6 ? f.DefaultValuesForNulls : null })
        .Concat(part.CustomFunctions.OfType<NativeFormula>().Where(f => f.Purpose == 11)
            .Select(f => new LayoutScript(f.Ordinal, f.Name, "Custom function", f.Basic ? "Basic" : "Crystal", "Auto", f.Text))).ToArray();

    private static (byte Code, int Width, int Bytes) Storage(int result) => result switch
    {
        1 => (6, 8, 8), 2 => (7, 8, 8), 3 => (8, 2, 2), 4 => (9, 4, 4), 5 => (10, 4, 4),
        6 => (15, 8, 8), 7 => (11, 32767, 65534),
        _ => throw new ArgumentException("Choose the result type for this formula.")
    };

    // A running-total condition (purpose 8) shares one name with every other condition; its slot identifies it.
    internal const byte RunningTotalCondition = 8;
    internal const string RunningTotalConditionName = "Running Total Condition Formula";

    internal static Prepared Prepare(ReportDefinitionPart part, ScriptChange change, bool formatProperty = false, NativeFormula? sourceTemplate = null, ReportDefinitionPart? root = null,
        byte? purpose = null)
    {
        // The formula of a running total's condition or of a group's order, which no workshop lists.
        bool condition = purpose != null;
        var original = change.Ordinal is int id ? (id < 0 ? part.CustomFunctions.ElementAtOrDefault(~id) : part.Formulas.ElementAtOrDefault(id)) ??
            throw new ArgumentException("Select an existing script in this report.") : null;
        if (original != null && ((Kind(original) == null && original.Purpose != 11 && original.Purpose != purpose) ||
            original.Name != change.Name || condition != (original.Purpose == purpose)))
            throw new ArgumentException("This script no longer matches the selection. Reopen the workshop.");
        bool function = original?.Purpose == 11 || original == null && change.Kind == "Custom function";
        if (!formatProperty && !condition && original == null && change.Kind is not ("Custom function" or "Formula field")) throw new ArgumentException("Choose a formula field or a custom function.");
        string name = change.Name.Trim();
        if (original == null)
        {
            if (Pool(part) == null) throw new ArgumentException("This native field manager cannot accept new formulas.");
            if (name.Length is 0 or > 127 || name[0] is '@' or '?' or '#' or '%' || name.Any(char.IsControl) ||
                name.IndexOfAny(['{', '}']) >= 0 || !NativeFormula.IsSupported(name))
                throw new ArgumentException("Enter a formula name of 1 to 127 characters without braces, control characters or a leading field prefix.");
            if (function && (!(char.IsAsciiLetter(name[0]) || name[0] == '_') || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_'))))
                throw new ArgumentException("Use a function identifier with letters, numbers or underscores.");
            if (!formatProperty && !condition && part.Formulas.Concat(part.CustomFunctions).OfType<NativeFormula>().Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"A script named '{name}' already exists in this report.");
            if (!formatProperty && !condition && !function && part.ReportFields.ConflictingRankedFormula(name) is { } rankedSource)
                throw new ArgumentException($"@{name} and {rankedSource} print under the same name. Choose another name for the new formula to preserve the ranked summary.");
        }
        bool basic = change.Syntax switch { "Crystal" => false, "Basic" => true, _ => throw new ArgumentException("Choose Crystal or Basic syntax.") };
        bool selection = original?.Purpose is 1 or 2 or 23;
        if (change.DefaultValuesForNulls.HasValue && (function || original is { Purpose: not (0 or 6) } or { DefaultValuesForNulls: null }))
            throw new ArgumentException("This script's null treatment cannot be changed.");
        if (basic && selection) throw new ArgumentException("Selection formulas use Crystal syntax.");
        string source = NativeFormula.NormalizeLineBreaks(change.Text);
        if (!FormulaString.Supported(source)) throw new ArgumentException($"Use valid Unicode formula text of up to {NativeFormula.MaxTextBytes} stored bytes without NUL.");
        if (!selection && string.IsNullOrWhiteSpace(source)) throw new ArgumentException("Enter a formula.");
        var stored = sourceTemplate ?? original;
        int storedType = stored == null ? 0 : ResultKind(stored.ResultCode);
        if (stored is { Purpose: 0 or 6 } && change.DefaultValuesForNulls is bool defaults && defaults != stored.DefaultValuesForNulls &&
            basic == stored.Basic && source == NativeFormula.NormalizeLineBreaks(stored.Text) &&
            storedType > 0 && change.ResultType == Types[storedType])
        {
            // Detaching a shared property can change the destination ordinal. The source and its native
            // dependencies still belong together, including external functions the editor cannot author.
            return new(original, name, stored.Text, basic, Storage(storedType), stored.Dependencies, [], -1, null, [])
                { ChangesOnlyNullTreatment = true };
        }
        var functions = Functions(part);
        var formula = new ReportFormula(source, basic) { FunctionName = function ? name : null };
        if (function) functions[name] = formula;
        var check = FormulaEngine.CheckFormulas([formula], part.ScriptTypes, functions)[0];
        if (check.Error is { } error && !(selection && string.IsNullOrWhiteSpace(source))) throw new ArgumentException(error);
        // A calculation with a field of another type prints an invented value. One that the stored formula has already stays,
        // so that an edit elsewhere in it still saves.
        if (check.TypeProblems.Count > 0 && check.NewTypeProblem(stored == null ? null : FormulaEvaluationTime.CheckAll(part, [stored.Expression])[0]) is { } mismatch)
            throw new ArgumentException(mismatch.Place + mismatch.Message);
        int selects = original == null ? 0 : StoredFormulaFields.Selects(original, StoredFormulaFields.Listed(part));
        if (selects != 0 && !string.IsNullOrWhiteSpace(source)) FormulaEvaluationTime.CheckSelection(part, original!, selects == 2, formula, check);
        if (selects == 0 && original?.Purpose is 0 or 11) FormulaEvaluationTime.CheckSelectionsWith(part, original, formula, check);
        int result = change.ResultType == "Auto" ? check.ResultKind : Array.IndexOf(Types, change.ResultType);
        if (selection) result = 3;
        else if (selects != 0)
        {
            // This report stores its selection as a formula field.
            if (check.ResultKind is not (0 or 3) || change.ResultType is not ("Auto" or "Boolean"))
                throw new ArgumentException($"This formula selects the {(selects == 1 ? "records" : "groups")} of the report and needs the result type Boolean.");
            result = 3;
        }
        if (!function && check.ResultKind != 0 && result != check.ResultKind)
            throw new ArgumentException($"The formula returns {(check.ResultKind < Types.Length ? Types[check.ResultKind] : "a collection")}. The selected result type is {change.ResultType}.");
        var type = function ? default : Storage(result);
        if (!function && original is { Purpose: 0 } && ResultKind(original.ResultCode) != result &&
            UsedBySubreportLink(part, original, root))
            throw new ArgumentException("This formula is used by a subreport link and cannot change its result type.");
        var readers = original is { Purpose: 0 } && ResultKind(original.ResultCode) != result || original?.Purpose == 11
            ? Readers(part, original, result, functions, root) : [];
        foreach (var (field, next) in readers.Concat(original is { Purpose: 0 } && ResultKind(original.ResultCode) != result ? [new Retyped(original, type)] : []))
        {
            if (NativeGroupCondition.Compares(part.Records, "@" + field.Name))
                throw new ArgumentException($"The group on {{@{field.Name}}} is in specified order, and its named groups compare {{@{field.Name}}} with values of type {Types[ResultKind(field.ResultCode)]}. Change the order of the group first.");
            if (SummaryTypes.Blocks(part, field, next.Code, edited: field == original) is { } total)
                throw new ArgumentException(field == original ? $"{total}." : $"{{@{field.Name}}} takes its result type from this {(function ? "function" : "formula")}. {total}.");
        }
        var deps = new List<FormulaDependency>();
        var declarations = new List<byte[]>();
        int lastDb = -1;
        var choices = part.ReportFields.Choices.ToDictionary(f => f.Source, StringComparer.OrdinalIgnoreCase);
        var donors = part.Formulas.OfType<NativeFormula>().SelectMany(f => f.Dependencies)
            .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pictureNullChecks = check.Adjacent.Where(a => a.Operation.EndsWith("IsNull", StringComparison.Ordinal))
            .ToLookup(a => a.Name, StringComparer.OrdinalIgnoreCase);
        var references = check.References.ToLookup(r => r.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var callee in part.CustomFunctions.OfType<NativeFormula>().Where(f => check.Calls.Contains(f.Name, StringComparer.OrdinalIgnoreCase)))
            if (known.Add(callee.Name)) deps.Add(Dependency(callee.Name, 11, ~callee.Ordinal));
        foreach (var reference in check.References)
        {
            string field = reference.Name;
            if (!known.Add(field)) continue;
            if (field.StartsWith('@') && Reaches(part, field[1..], name))
                throw new ArgumentException($"Circular formula reference through {{{field}}}.");
            if (choices.TryGetValue(field, out var choice))
            {
                var (entry, pool) = part.ReportFields.Resolve(choice.Kind, choice.Source);
                deps.Add(Dependency(entry.Source, pool, entry.Slot));
            }
            else if (part.DatabaseFields.FindForFormula(field, pictureNullChecks[field].Count() == references[field].Count()) is { } database)
            {
                int slot = database.Slot;
                if (database.Declaration is { } pending)
                {
                    slot += declarations.Count;
                    if (slot >= ushort.MaxValue) throw new ArgumentException("The database field manager is full.");
                    declarations.Add(DatabaseDeclaration(pending));
                    lastDb = slot;
                }
                deps.Add(Dependency(database.Source, 0, slot));
            }
            else if (donors.TryGetValue(field, out var donor)) deps.Add(donor);
            else throw new ArgumentException($"Unknown field {{{field}}} in this report.");
        }
        // Some stored dependencies are implicit, for example a subtotal or a localized print special.
        if (original != null)
            foreach (var dep in original.Dependencies.Where(d => d.Entry[^3] is 2 or 3 or 4 && known.Add(d.Name))) deps.Add(dep);
        return new(original, name, source, basic, type, deps, declarations, lastDb, check.ParameterCount, NativeVariables.New(part, check.Variables))
            { Readers = readers };
    }

    /// <summary>The formula fields that read the edited formula field or custom function, directly or through others, and
    /// get another result type from the edit. A formula keeps the type it stores when the engine gives it the same type
    /// as before, or cannot tell its type.</summary>
    private static List<Retyped> Readers(ReportDefinitionPart part, NativeFormula edited, int result,
        IReadOnlyDictionary<string, ReportFormula> functions, ReportDefinitionPart? root)
    {
        bool function = edited.Purpose == 11;
        bool reshaped = function && Reshaped(part, edited, functions);
        int listed = StoredFormulaFields.Listed(part);
        var fields = RunningTotalFormulas.Named(part).Values.Where(f => f.Ordinal != edited.Ordinal && ResultKind(f.ResultCode) != 0 &&
            StoredFormulaFields.Selects(f, listed) == 0).ToArray();
        var before = FormulaEvaluationTime.CheckAll(part, fields.Select(f => f.Expression).ToArray());
        var calls = function ? functions.Where(f => !f.Key.Equals(edited.Name, StringComparison.OrdinalIgnoreCase)).ToArray() : [];
        var callChecks = FormulaEvaluationTime.CheckAll(part, calls.Select(f => f.Value with { FunctionName = f.Key }).ToArray());
        var nodes = fields.Select((f, i) => (Name: "@" + f.Name, Reads: FormulaEvaluationTime.Next(before[i], references: true).ToArray()))
            .Concat(calls.Select((f, i) => (Name: "()" + f.Key, Reads: FormulaEvaluationTime.Next(callChecks[i], references: false).ToArray()))).ToArray();
        var reached = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { (function ? "()" : "@") + edited.Name };
        bool grew;
        do
        {
            grew = false;
            foreach (var (name, reads) in nodes)
                if (reads.Any(reached.Contains)) grew |= reached.Add(name);
        } while (grew);

        var affected = Enumerable.Range(0, fields.Length).Where(i => reached.Contains("@" + fields[i].Name)).ToArray();
        // The engine finds a type under the name in lower case.
        static string Key(NativeFormula f) => "@" + f.Name.ToLowerInvariant();
        var types = new Dictionary<string, int>(part.ScriptTypes);
        if (!function) types[Key(edited)] = result;
        var sources = affected.Select(i => fields[i].Expression).ToArray();
        FormulaEngine.Check[] after;
        bool changed;
        int rounds = 0;
        // Each round moves the types one formula further along the longest chain of references.
        do
        {
            changed = false;
            after = FormulaEvaluationTime.CheckAll(part, sources, types, functions);
            for (int n = 0; n < affected.Length; n++)
            {
                var (field, was, now) = (fields[affected[n]], before[affected[n]], after[n]);
                if (now.Error != null || now.ResultKind is 0 || now.ResultKind >= Types.Length) continue;
                int type = was.Error == null && was.ResultKind == now.ResultKind ? ResultKind(field.ResultCode) : now.ResultKind;
                if (types.GetValueOrDefault(Key(field)) == type) continue;
                types[Key(field)] = type;
                changed = true;
            }
        } while (changed && ++rounds <= affected.Length);

        var retyped = new List<Retyped>();
        for (int n = 0; n < affected.Length; n++)
        {
            var field = fields[affected[n]];
            // A custom function can also lose or gain a parameter. A formula that fails for that reason, whatever the types
            // of the formulas it reads, is edited after the function.
            string? error = after[n].NewTypeProblem(before[affected[n]]) is { } mismatch ? mismatch.Place + mismatch.Message
                : before[affected[n]].Error == null && after[n].Error is { } failure &&
                    (!reshaped || FormulaEvaluationTime.CheckAll(part, [sources[n]], functions: functions)[0].Error == null) ? failure : null;
            if (error != null)
                throw new ArgumentException((function ? $"{{@{field.Name}}} reads a formula that uses this function and does not work with its new result type"
                    : $"{{@{field.Name}}} uses this formula and does not work with the result type {Types[result]}") + $": {error.TrimEnd('.')}. Change {{@{field.Name}}} first.");
            int type = types[Key(field)];
            if (type == ResultKind(field.ResultCode)) continue;
            if (UsedBySubreportLink(part, field, root))
                throw new ArgumentException($"{{@{field.Name}}} takes its result type from this {(function ? "function" : "formula")}. It is used by a subreport link and cannot change its result type.");
            retyped.Add(new(field, Storage(type)));
        }
        CheckOtherReaders(part, types, functions, function, reshaped);
        return retyped;
    }

    // The selections and conditions are no fields, and nothing takes a type from them. They can compare the edited formula
    // with a value of its old type.
    private static void CheckOtherReaders(ReportDefinitionPart part, IReadOnlyDictionary<string, int> types,
        IReadOnlyDictionary<string, ReportFormula> functions, bool function, bool reshaped)
    {
        string edited = function ? "this function" : "this formula";
        int listed = StoredFormulaFields.Listed(part);
        var uses = NativeConditions.CountUses(part.Records);
        var others = part.Formulas.OfType<NativeFormula>().Where(f => f.Text.Length > 0 &&
            (StoredFormulaFields.Selects(f, listed) != 0 || f.Purpose is 23 or RunningTotalCondition or NativeGroupCondition.SortFormulaPurpose || f.Purpose == 6 && uses.ContainsKey(f.Ordinal))).ToArray();
        var before = FormulaEvaluationTime.CheckAll(part, others.Select(f => f.Expression).ToArray());
        var after = FormulaEvaluationTime.CheckAll(part, others.Select(f => f.Expression).ToArray(), types, functions);
        for (int i = 0; i < others.Length; i++)
        {
            string? problem = after[i].NewTypeProblem(before[i])?.Message;
            // A function with other parameters breaks its callers whatever the types are. They are edited after it.
            if (problem == null && before[i].Error == null && after[i].Error is { } failure &&
                (!reshaped || FormulaEvaluationTime.CheckAll(part, [others[i].Expression], functions: functions)[0].Error == null)) problem = failure.TrimEnd('.');
            int selects = StoredFormulaFields.Selects(others[i], listed);
            // What a selection or a condition gives has one type, such as true or false. The edit can change it. A group
            // keeps its stored order when its formula gives none, and the preview says so.
            if (problem == null && others[i].Purpose != NativeGroupCondition.SortFormulaPurpose && before[i].Error == null && after[i].Error == null &&
                before[i].ResultKind is > 0 and var was && after[i].ResultKind is > 0 and var now && was < Types.Length && now < Types.Length && !Same(was, now))
            {
                int needed = selects != 0 || others[i].Purpose is 23 or RunningTotalCondition ? 3 : ResultKind(others[i].ResultCode);
                // An edit that gives the right type repairs the report.
                if (!Same(needed, now)) problem = $"it would give a value of type {Types[now]} instead of {Types[needed == 0 ? was : needed]}";
            }
            if (problem == null) continue;
            string name = (selects == 0 ? others[i].Purpose : selects) switch
            {
                1 => "The record selection", 2 => "The group selection", 23 => "The saved data selection", 6 => $"The condition {others[i].Name}",
                RunningTotalCondition => "The condition of a running total", _ => "The order formula of a group"
            };
            throw new ArgumentException($"{name} uses {edited} and does not work with its new result type: {problem}. Change {char.ToLowerInvariant(name[0])}{name[1..]} first.");
        }
    }

    // Whether a call of a custom function can fail with the new text because of the parameters.
    private static bool Reshaped(ReportDefinitionPart part, NativeFormula edited, IReadOnlyDictionary<string, ReportFormula> functions)
    {
        const int Optional = 128;
        if (functions.FirstOrDefault(f => f.Key.Equals(edited.Name, StringComparison.OrdinalIgnoreCase)).Value is not { } next) return true;
        var kinds = FormulaEvaluationTime.CheckAll(part, [edited.Expression with { FunctionName = edited.Name }, next with { FunctionName = edited.Name }], functions: functions)
            .Select(c => c.ParameterKinds).ToArray();
        if (kinds[0] is not { } old || kinds[1] is not { } now || now.Count < old.Count) return true;
        // A parameter that a call can leave out breaks no call.
        return !now.Select((kind, i) => i < old.Count ? kind == old[i] || kind == old[i] + Optional : kind >= Optional).All(fits => fits);
    }

    private static bool Same(int one, int other) => one == other || one is 1 or 2 && other is 1 or 2;

    // A new type takes the bytes of the old one, so every offset in the payload stays valid.
    private static byte[] Retype(byte[] payload, IReadOnlyList<Retyped> readers)
    {
        if (readers.Count == 0) return payload;
        var result = (byte[])payload.Clone();
        foreach (var (formula, type) in readers)
        {
            using var record = new MemoryStream();
            formula.Write(record, payload, formula.Text, formula.Dependencies, resultType: type);
            if (record.Length != formula.End - formula.Wrapper.StreamOffset) throw new InvalidDataException($"The result type of {{@{formula.Name}}} cannot be changed in place.");
            record.ToArray().CopyTo(result, formula.Wrapper.StreamOffset);
        }
        return result;
    }

    private static FormulaDependency Dependency(string name, byte pool, int slot) => new(name, [..String(name), pool, ..UInt16(slot)]);

    private static bool Reaches(ReportDefinitionPart part, string start, string target)
    {
        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = part.Formulas.OfType<NativeFormula>().Where(f => f.Purpose == 0).ToLookup(f => f.Name, StringComparer.OrdinalIgnoreCase);
        pending.Push(start);
        while (pending.TryPop(out var name))
        {
            if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase)) return true;
            if (!visited.Add(name)) continue;
            foreach (var dependency in fields[name].SelectMany(f => f.Dependencies).Where(d => d.Name.StartsWith('@')))
                pending.Push(dependency.Name[1..]);
        }
        return false;
    }

    private static bool Numeric(int resultKind) => Types[resultKind] is "Number" or "Currency";

    private static bool UsedBySubreportLink(ReportDefinitionPart part, NativeFormula formula, ReportDefinitionPart? root)
    {
        string reference = "@" + formula.Name;
        if (part.Records.Any(r => r.Tag == 262 && r.Data.Length > 6 &&
            reference.Equals(r.ReadMutf8String(2, out _), StringComparison.OrdinalIgnoreCase)))
            return true;
        return LinkedFormulaSlots(part, root).Contains(formula.Ordinal);
    }

    /// <summary>The slots of this subreport's formulas that a link in its placements names. The link
    /// stores the slot, so removing an earlier formula would point it at another one.</summary>
    internal static HashSet<int> LinkedFormulaSlots(ReportDefinitionPart part, ReportDefinitionPart? root) =>
        NativeSubreportLink.Selections(part, root).Where(s => s.Pool == NativeFieldPool.Formula.Pool).Select(s => s.Slot).ToHashSet();

    internal static byte[] Write(ReportDefinitionPart part, ScriptChange change, bool formatProperty = false, NativeFormula? sourceTemplate = null, ReportDefinitionPart? root = null,
        byte? purpose = null)
    {
        var plan = Prepare(part, change, formatProperty, sourceTemplate, root, purpose);
        var source = Retype(part.Payload, plan.Readers);
        using var output = new MemoryStream();
        int at;
        if (plan.Original is { } original)
        {
            at = original.Wrapper.StreamOffset;
            output.Write(source, 0, at);
            // Keep nonstandard numeric declarations and string widths on an unchanged body.
            var type = plan.Type;
            bool replaceType = ResultKind(original.ResultCode) != ResultKind(type.Code) || type.Code == 11 && original.Text != plan.Text;
            byte[]? trailer = plan.Parameters is int n ? NativeFunction.Options(original, n) : null;
            original.Write(output, source, plan.Text, plan.Dependencies, plan.Basic,
                replaceType && plan.Parameters == null ? type : null, trailer, change.DefaultValuesForNulls);
            output.Write(source.AsSpan(original.End));
        }
        else
        {
            var pool = Pool(part)!;
            bool function = plan.Parameters.HasValue;
            if (function && pool.FunctionCount == ushort.MaxValue) throw new ArgumentException("The custom function pool is full.");
            int countAt = pool.CountAt + (function ? 14 : 0);
            at = function ? pool.FunctionsAt : pool.InsertAt;
            output.Write(source, 0, countAt);
            output.Write(UInt16(((function ? pool.FunctionCount : pool.Count) + 1) ^ 0x0101));
            output.Write(source, countAt + 2, at - countAt - 2);
            var (code, width, bytes) = plan.Type;
            var value = function ? Frame(113, [..String(plan.Name), 0x80, 0xff, ..UInt16(0), ..String(""), ..Int32(0)]) :
                Frame(113, [..String(plan.Name), code, ..UInt16(width), ..String(""), ..Int32(bytes)]);
            var formula = Frame(118, [..value, ..UInt16(plan.Dependencies.Count), ..plan.Dependencies.SelectMany(d => d.Entry),
                ..FormulaString.Native(plan.Text), (byte)(function ? 11 : purpose ?? (formatProperty ? 6 : 0)), 0, ..new byte[14], (byte)(plan.Basic ? 1 : 0), (byte)(change.DefaultValuesForNulls == true ? 1 : 0), 0, 0]);
            output.Write(function ? Frame(335, [..formula, ..NativeFunction.Options(null, plan.Parameters!.Value)]) : Frame(119, [..formula, ..Int32(0)]));
            output.Write(source.AsSpan(at));
        }
        var payload = output.ToArray();
        if (plan.Declarations.Count > 0)
            payload = part.DatabaseFields.AppendDeclaration(payload, plan.LastDatabaseSlot, plan.Declarations.SelectMany(d => d).ToArray(), at);
        return ContentsCodec.Encode(NativeVariables.Append(payload, plan.NewVariables), part.Envelope);
    }
}
