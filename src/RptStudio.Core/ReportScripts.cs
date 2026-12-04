using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

public sealed record LayoutScript(int Ordinal, string Name, string Kind, string Syntax, string ResultType, string Text);
public sealed record ScriptChange(string Scope, string Name, string Syntax, string ResultType, string Text)
{
    // An ordinal distinguishes different controls' formatting formulas with the same native name.
    public int? Ordinal { get; init; }
}

internal static class ReportScripts
{
    internal sealed record FormulaPool(int Count, int CountAt, int InsertAt);
    internal sealed record Prepared(NativeFormula? Original, string Name, string Text, bool Basic,
        (byte Code, int Width, int Bytes) Type, IReadOnlyList<FormulaDependency> Dependencies,
        IReadOnlyList<byte[]> Declarations, int LastDatabaseSlot);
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
        return new(count, head.StreamOffset + 20, records[next].StreamOffset);
    }

    private static int ResultKind(byte native) => native switch {
        <= 6 => 1, 7 => 2, 8 => 3, 9 => 4, 10 => 5, 15 => 6, 11 => 7, _ => 0 };

    private static string? Kind(NativeFormula formula) => formula.Purpose switch
    {
        0 => "Formula field", 1 => "Record selection", 2 => "Group selection", 6 => "Formatting",
        23 => "Saved data selection", _ => null
    };

    internal static LayoutScript[] Describe(ReportDefinitionPart part) => part.Formulas.OfType<NativeFormula>()
        .Where(f => Kind(f) != null && ResultKind(f.ResultCode) != 0)
        .Select(f => new LayoutScript(f.Ordinal, f.Name, Kind(f)!, f.Basic ? "Basic" : "Crystal", Types[ResultKind(f.ResultCode)], f.Text)).ToArray();

    private static (byte Code, int Width, int Bytes) Storage(int result) => result switch
    {
        1 => (6, 8, 8), 2 => (7, 8, 8), 3 => (8, 2, 2), 4 => (9, 4, 4), 5 => (10, 4, 4),
        6 => (15, 8, 8), 7 => (11, 32767, 65534),
        _ => throw new ArgumentException("Choose the result type for this formula.")
    };

    internal static Prepared Prepare(ReportDefinitionPart part, ScriptChange change)
    {
        var original = change.Ordinal is int id ? part.Formulas.ElementAtOrDefault(id) ??
            throw new ArgumentException("Select an existing script in this report.") : null;
        if (original != null && (Kind(original) == null || original.Name != change.Name))
            throw new ArgumentException("This script no longer matches the selection. Reopen the workshop.");
        string name = change.Name.Trim();
        if (original == null)
        {
            if (Pool(part) == null) throw new ArgumentException("This native field manager cannot accept new formulas.");
            if (name.Length is 0 or > 127 || name[0] is '@' or '?' or '#' or '%' || name.Any(char.IsControl) ||
                name.IndexOfAny(['{', '}']) >= 0 || !NativeFormula.IsSupported(name))
                throw new ArgumentException("Enter a formula name of 1 to 127 characters without braces, control characters or a leading field prefix.");
            if (part.Formulas.OfType<NativeFormula>().Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"A script named '{name}' already exists in this report.");
        }
        bool basic = change.Syntax switch { "Crystal" => false, "Basic" => true, _ => throw new ArgumentException("Choose Crystal or Basic syntax.") };
        bool selection = original?.Purpose is 1 or 2 or 23;
        if (basic && selection) throw new ArgumentException("Selection formulas use Crystal syntax.");
        string source = NativeFormula.NormalizeLineBreaks(change.Text);
        if (!NativeFormula.IsSupported(source)) throw new ArgumentException($"Use up to {NativeFormula.MaxTextBytes} UTF-8 bytes of supported formula text.");
        if (!selection && string.IsNullOrWhiteSpace(source)) throw new ArgumentException("Enter a formula.");
        var types = new Dictionary<string, int>();
        foreach (var field in part.DatabaseFields.Declared) types[field.Source.ToLowerInvariant()] = ResultKind(field.NativeType!.Type);
        foreach (var field in part.Formulas.OfType<NativeFormula>().Where(f => f.Purpose == 0))
            types["@" + field.Name.ToLowerInvariant()] = ResultKind(field.ResultCode);
        var check = FormulaEngine.CheckFormulas([new(source, basic)], types)[0];
        if (check.Error is { } error && !(selection && string.IsNullOrWhiteSpace(source))) throw new ArgumentException(error);
        int result = change.ResultType == "Auto" ? check.ResultKind : Array.IndexOf(Types, change.ResultType);
        if (selection) result = 3;
        if (check.ResultKind != 0 && result != check.ResultKind)
            throw new ArgumentException($"The formula returns {(check.ResultKind < Types.Length ? Types[check.ResultKind] : "a collection")}. The selected result type is {change.ResultType}.");
        var type = Storage(result);
        var deps = new List<FormulaDependency>();
        var declarations = new List<byte[]>();
        int lastDb = -1;
        var choices = part.ReportFields.Choices.ToDictionary(f => f.Source, StringComparer.OrdinalIgnoreCase);
        var donors = part.Formulas.OfType<NativeFormula>().SelectMany(f => f.Dependencies)
            .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            else if (part.DatabaseFields.Sources.Contains(field, StringComparer.OrdinalIgnoreCase))
            {
                var entry = part.DatabaseFields.Resolve(field);
                int slot = entry.Slot;
                if (entry.Declaration is { } pending)
                {
                    slot += declarations.Count;
                    if (slot >= ushort.MaxValue) throw new ArgumentException("The database field manager is full.");
                    declarations.Add(DatabaseDeclaration(pending));
                    lastDb = slot;
                }
                deps.Add(Dependency(entry.Source, 0, slot));
            }
            else if (donors.TryGetValue(field, out var donor)) deps.Add(donor);
            else throw new ArgumentException($"Unknown field {{{field}}} in this report.");
        }
        // Some stored dependencies are implicit, for example a subtotal or a localized print special.
        if (original != null)
            foreach (var dep in original.Dependencies.Where(d => known.Add(d.Name))) deps.Add(dep);
        return new(original, name, source, basic, type, deps, declarations, lastDb);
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

    internal static byte[] Write(ReportDefinitionPart part, ScriptChange change)
    {
        var plan = Prepare(part, change);
        using var output = new MemoryStream();
        int at;
        if (plan.Original is { } original)
        {
            at = original.Wrapper.StreamOffset;
            output.Write(part.Payload, 0, at);
            // Keep nonstandard numeric declarations and string widths on an unchanged body.
            var type = plan.Type;
            bool replaceType = ResultKind(original.ResultCode) != ResultKind(type.Code) || type.Code == 11 && original.Text != plan.Text;
            original.Write(output, part.Payload, plan.Text, plan.Dependencies, plan.Basic, replaceType ? type : null);
            output.Write(part.Payload.AsSpan(original.End));
        }
        else
        {
            var pool = Pool(part)!;
            at = pool.InsertAt;
            output.Write(part.Payload, 0, pool.CountAt);
            output.Write(UInt16((pool.Count + 1) ^ 0x0101));
            output.Write(part.Payload, pool.CountAt + 2, at - pool.CountAt - 2);
            var (code, width, bytes) = plan.Type;
            var value = Frame(113, [..String(plan.Name), code, ..UInt16(width), ..String(""), ..Int32(bytes)]);
            var formula = Frame(118, [..value, ..UInt16(plan.Dependencies.Count), ..plan.Dependencies.SelectMany(d => d.Entry),
                ..String(plan.Text), 0, 0, ..new byte[14], (byte)(plan.Basic ? 1 : 0), 0, 0, 0]);
            output.Write(Frame(119, [..formula, ..Int32(0)]));
            output.Write(part.Payload.AsSpan(at));
        }
        var payload = output.ToArray();
        if (plan.Declarations.Count > 0)
            payload = part.DatabaseFields.AppendDeclaration(payload, plan.LastDatabaseSlot, plan.Declarations.SelectMany(d => d).ToArray(), at);
        return ContentsCodec.Encode(payload, part.Envelope);
    }
}
