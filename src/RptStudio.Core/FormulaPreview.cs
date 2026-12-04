using System.Text;
using System.Text.Json;
using Wasmtime;

namespace RptStudio.Core;

public sealed record ReportFormula(string Text, bool Basic = false);
public sealed record PreviewObject(bool Hidden, string? Text);
public sealed record PreviewSection(bool Hidden, IReadOnlyList<PreviewObject> Objects);
public sealed record FormulaPreview(IReadOnlyList<PreviewSection> Sections, IReadOnlyList<string> Diagnostics);

internal static class FormulaEngine
{
    private static readonly Lazy<(Engine Engine, Module Module)> Runtime = new(() =>
    {
        using var config = new Config().WithFuelConsumption(true);
        var engine = new Engine(config);
        using var source = typeof(FormulaEngine).Assembly.GetManifestResourceStream("RptStudio.Formulas.wasm")!;
        return (engine, Module.FromStream(engine, "report formulas", source));
    });

    internal sealed record Rule(string Id, ReportFormula Formula, string? Current = null);
    internal sealed record Answer(JsonElement Value, string? Error);

    internal static Dictionary<string, Answer> Evaluate(JsonElement values, IReadOnlyDictionary<string, ReportFormula> definitions, List<Rule> rules)
    {
        if (rules.Count == 0) return [];
        return EvaluateRows([values], definitions, rules, DateOnly.FromDateTime(DateTime.Today), false)[0];
    }

    internal static Dictionary<string, Answer>[] EvaluateRows(JsonElement[] rows, IReadOnlyDictionary<string, ReportFormula> definitions,
        List<Rule> rules, DateOnly reportDate, bool preferInputs)
    {
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { rows, definitions, rules, reportDate, preferInputs }, JsonSerializerOptions.Web);
        if (request.Length > 4 * 1024 * 1024) throw new ArgumentException("The preview formulas and row exceed 4 MiB.");
        return Call(request, response => response.GetProperty("results").Deserialize<Dictionary<string, Answer>[]>(JsonSerializerOptions.Web)!);
    }

    internal sealed record Reference(string Name, string? Summary);
    internal sealed record Check(string? Error, IReadOnlyList<Reference> References, IReadOnlyList<string> Identifiers);

    /// <summary>Parse each formula in its stored dialect without evaluating it.</summary>
    internal static Check[] CheckFormulas(IReadOnlyList<ReportFormula> checks)
    {
        if (checks.Count == 0) return [];
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { rows = Array.Empty<object>(), definitions = new Dictionary<string, ReportFormula>(),
            rules = Array.Empty<Rule>(), reportDate = "2000-01-01", preferInputs = false, checks }, JsonSerializerOptions.Web);
        if (request.Length > 4 * 1024 * 1024) throw new ArgumentException("The formulas exceed 4 MiB.");
        var result = Call(request, response => response.GetProperty("checks").Deserialize<Check[]>(JsonSerializerOptions.Web)!);
        if (result.Length != checks.Count) throw new InvalidDataException("The formula engine returned an incomplete check.");
        return result;
    }

    private static T Call<T>(byte[] request, Func<JsonElement, T> read)
    {
        try
        {
            var runtime = Runtime.Value;
            using var store = new Store(runtime.Engine);
            store.SetLimits(memorySize: 64 * 1024 * 1024);
            store.Fuel = 100_000_000;
            using var linker = new Linker(runtime.Engine);
            var instance = linker.Instantiate(store, runtime.Module);
            var memory = instance.GetMemory("memory")!;
            int start = instance.GetFunction<int,int>("input")!(request.Length);
            request.CopyTo(memory.GetSpan(start, request.Length));
            long result = instance.GetFunction<long>("calculate")!();
            int size = (int)result;
            if (size is < 0 or > 4 * 1024 * 1024) throw new InvalidDataException("The formula result exceeds 4 MiB.");
            using var response = JsonDocument.Parse(memory.GetSpan(result >>> 32, size).ToArray());
            if (response.RootElement.TryGetProperty("error", out var error)) throw new ArgumentException(error.GetString());
            return read(response.RootElement);
        }
        catch (WasmtimeException ex) { throw new InvalidDataException("The formula preview exceeded its execution limits.", ex); }
    }

    internal static FormulaPreview Preview(ReportLayout layout, string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > 256 * 1024) throw new ArgumentException("Use a preview row of 256 KiB or less.");
        using var data = JsonDocument.Parse(json);
        if (data.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("Use one JSON object for the preview row.");
        var row = data.RootElement;
        var clock = DateOnly.FromDateTime(DateTime.Today);
        if (row.TryGetProperty("row", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object &&
            row.TryGetProperty("reportDate", out _) && row.EnumerateObject().All(p => p.Name is "row" or "reportDate"))
        {
            clock = RecordFormulas.ReportDate(row);
            row = wrapped;
        }
        var rules = new List<Rule>();
        var diagnostics = new List<string>();
        var byText = layout.Formulas.Values.ToLookup(f => f.Text);
        void Condition(string id, string? condition, string? field = null)
        {
            if (!string.IsNullOrWhiteSpace(condition))
                rules.Add(new(id, byText[condition].FirstOrDefault() ?? new(condition, layout.BasicConditions.Contains(condition)), field));
        }
        for (int i = 0; i < layout.Sections.Count; i++)
        {
            var section = layout.Sections[i];
            Condition($"s{i}", section.SuppressFormula);
            for (int j = 0; j < section.Objects.Count; j++)
            {
                var obj = section.Objects[j];
                Condition($"h{i}/{j}", obj.SuppressFormula, obj.Binding);
                if (obj.Kind == "Field" && obj.GridId == null && obj.Binding is { Length: > 0 } field)
                    rules.Add(new($"v{i}/{j}", new("{" + field + "}"), field));
            }
        }
        var results = rules.Count == 0 ? [] : EvaluateRows([layout.Inputs?.Bind(row) ?? row], layout.Formulas, rules, clock, false)[0];
        bool Hidden(string id, string name, bool fallback)
        {
            if (!results.TryGetValue(id, out var answer)) return fallback;
            if (answer.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) return answer.Value.GetBoolean();
            diagnostics.Add(name + " visibility: " + (answer.Error ?? "expected a Boolean result"));
            return fallback;
        }
        var sections = layout.Sections.Select((s, i) => new PreviewSection(Hidden($"s{i}", s.Name, s.Suppressed),
            s.Objects.Select((o, j) =>
            {
                string? text = null;
                if (results.TryGetValue($"v{i}/{j}", out var answer))
                {
                    if (answer.Error == null) text = answer.Value.ToString();
                    else diagnostics.Add((o.Name.Length == 0 ? o.Text : o.Name) + ": " + answer.Error);
                }
                return new PreviewObject(Hidden($"h{i}/{j}", o.Name, o.Suppressed), text);
            }).ToArray())).ToArray();
        return new(sections, diagnostics.Distinct().ToArray());
    }
}
