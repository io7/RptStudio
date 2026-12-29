using System.Globalization;
using System.Text;
using System.Text.Json;
using Wasmtime;

namespace RptStudio.Core;

public sealed record ReportFormula(string Text, bool Basic = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FunctionName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DefaultValuesForNulls { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ResultKind { get; init; }
}
public sealed record PreviewObject(bool Hidden, string? Text, string? Color = null, string? Background = null, bool? Bold = null, bool? Italic = null,
    IReadOnlyDictionary<string,string>? Styles = null);
public sealed record PreviewSection(bool Hidden, IReadOnlyList<PreviewObject> Objects, string? Background = null);
public sealed record FormulaPreview(IReadOnlyList<PreviewSection> Sections, IReadOnlyList<string> Diagnostics);

internal static partial class FormulaEngine
{
    internal const int MaxRequestBytes = 4 * 1024 * 1024;

    // The formula engine stopped at one of its limits (fuel, memory, a request or a result over 4 MiB): the work was too
    // large, not wrong. The exception keeps the type that callers already handle and carries this mark.
    private const string LimitMark = "RptStudio.FormulaEngineLimit";
    private static T AtLimit<T>(T ex) where T : Exception
    {
        ex.Data[LimitMark] = true;
        return ex;
    }
    internal static bool ReachedLimit(Exception ex) => ex.Data.Contains(LimitMark);

    private const string EventMark = "RptStudio.FormulaEvent";
    // The index of the print event whose formula failed.
    internal static int? FailedEvent(Exception ex) => ex.Data[EventMark] as int?;

    // Wasmtime's signal handlers take the processor fault of an integer division by zero away from .NET, also one in the
    // report engine's own code. A later garbage collection then hangs or ends the process. Explicit checks need no handler.
    internal static Config LimitedConfig() => new Config().WithFuelConsumption(true).WithSignalsBasedTraps(false);

    private static readonly Lazy<(Engine Engine, Module Module)> Runtime = new(() =>
    {
        using var config = LimitedConfig();
        var engine = new Engine(config);
        using var source = typeof(FormulaEngine).Assembly.GetManifestResourceStream("RptStudio.Formulas.wasm")!;
        return (engine, Module.FromStream(engine, "report formulas", source));
    });

    internal sealed record Rule(string Id, ReportFormula Formula, string? Current = null);
    internal sealed record Answer(JsonElement Value, string? Error, bool Default = false, bool NativeError = false, string? Iso = null,
        string[]? Reads = null);

    internal static bool TryDecodeColor(Answer answer, out string? color, out string? error)
    {
        color = null; error = null;
        if (answer.Default) return true;
        if (answer.Error != null) { error = answer.Error; return false; }
        if (answer.Value.ValueKind != JsonValueKind.Number || !answer.Value.TryGetDouble(out double raw) || !double.IsFinite(raw))
        {
            error = "expected a Crystal color value";
            return false;
        }
        long value = (long)Math.Round(raw);
        if (value == -1) { color = "transparent"; return true; }
        if (value < 0 || value > 0xFFFFFF) { error = "expected a Crystal color value"; return false; }
        int r = (int)(value & 0xFF), g = (int)((value >> 8) & 0xFF), b = (int)((value >> 16) & 0xFF);
        color = $"#{r:X2}{g:X2}{b:X2}";
        return true;
    }

    internal static bool TryDecodeFontStyle(Answer answer, out bool? bold, out bool? italic, out string? error)
    {
        bold = null; italic = null; error = null;
        if (answer.Default) return true;
        if (answer.Error != null) { error = answer.Error; return false; }
        if (answer.Value.ValueKind != JsonValueKind.Number || !answer.Value.TryGetDouble(out double raw) || !double.IsFinite(raw))
        {
            error = "expected a Crystal font style value";
            return false;
        }
        int style = (int)Math.Round(raw);
        if (style is < 0 or > 3) { error = "expected a Crystal font style value"; return false; }
        bold = (style & 1) != 0;
        italic = (style & 2) != 0;
        return true;
    }

    internal static Dictionary<string, Answer> Evaluate(JsonElement values, IReadOnlyDictionary<string, ReportFormula> definitions, List<Rule> rules)
    {
        if (rules.Count == 0) return [];
        return EvaluateRows([values], definitions, rules, PrintClock.Read(), false)[0];
    }

    internal static Dictionary<string, Answer>[] EvaluateRows(JsonElement[] rows, IReadOnlyDictionary<string, ReportFormula> definitions,
        List<Rule> rules, PrintClock printClock, bool preferInputs, IReadOnlyList<string>? parameters = null, IReadOnlyDictionary<string, ReportFormula>? functions = null,
        bool groupSelection = false, PrintPosition[]? recordPositions = null, ReportLayout.SelectionText? selections = null, FormulaInputs? inputs = null,
        FormulaNulls? nulls = null, bool ignoreCase = false, Instance? instance = null, FormulaCulture? culture = null, bool traceReads = false)
    {
        nulls ??= inputs?.Nulls;
        // They have the types of the fields. An If without an Else has the default of its type, also where the field is null.
        if (nulls?.ConvertDatabase != true && !rules.Select(r => r.Formula).Concat(definitions.Values).Any(NeedsTypes))
            nulls = null;
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { rows, definitions, rules, reportDate = printClock.Date, reportTime = printClock.Time, nowText = printClock.LocalTimeText, fixedPrint = printClock.Stored, preferInputs, groupSelection, recordPositions, selections, nulls, ignoreCase = inputs?.IgnoreTextCase ?? ignoreCase, modification = inputs?.Modification,
            parameters = parameters ?? [], functions = functions ?? new Dictionary<string, ReportFormula>(), culture = culture ?? FormulaCulture.Current, traceReads }, JsonSerializerOptions.Web);
        if (request.Length > MaxRequestBytes) throw AtLimit(new ArgumentException("The preview formulas and row exceed 4 MiB."));
        return instance == null ? Call(request, Results) : instance.Call(request, Results);
        static Dictionary<string, Answer>[] Results(JsonElement response) => response.GetProperty("results").Deserialize<Dictionary<string, Answer>[]>(JsonSerializerOptions.Web)!;
    }

    internal static bool NeedsTypes(ReportFormula formula) => formula.DefaultValuesForNulls ||
        formula.Text.Contains("if", StringComparison.OrdinalIgnoreCase) || formula.Text.Contains("select", StringComparison.OrdinalIgnoreCase);

    internal sealed record PrintScript(string Name, ReportFormula Formula, int Scope, string? Property = null, string? Current = null,
        [property: System.Text.Json.Serialization.JsonIgnore] string[]? OrderedInputs = null,
        [property: System.Text.Json.Serialization.JsonIgnore] bool BeforeRecords = false,
        [property: System.Text.Json.Serialization.JsonIgnore] bool NeedsPage = false,
        [property: System.Text.Json.Serialization.JsonIgnore] bool NeedsRecord = false);
    internal sealed record PrintPosition(int Number, int Count);
    internal sealed record PrintEvent(int Script, int Instance, Dictionary<string, object?> Values,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? PlacedValue = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, int>? EarlierValues = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PrintPosition? Page = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PrintPosition? Record = null)
    {
        // Absolute result slot. A retry may omit a format that uses its stored setting.
        public int Index { get; init; }
    }

    // Tests read each print request's scripts and events here before it is sent.
    internal static readonly AsyncLocal<Action<IReadOnlyList<PrintScript>, IReadOnlyList<PrintEvent>>?> PrintRequestSent = new();

    internal sealed record Reference(string Name, string? Summary, bool After = false);
    internal sealed record Variable(string Name, byte Kind, byte Scope, bool Assigned = true, bool Own = false);
    internal sealed record RecordLayout(string Predicate, double[]? Numbers);
    internal sealed record AdjacentField(string Name, string Operation);
    internal sealed record GroupField(string Name, string Period)
    {
        internal string Input => "\u0001groupname:" + Period + ":" + Name;
    }
    internal sealed record Balance(string Source, string Display, bool Currency);
    internal sealed record Check(string? Error, IReadOnlyList<Reference> References, IReadOnlyList<string> Identifiers, int ResultKind, int? ParameterCount,
        IReadOnlyList<string> Calls, IReadOnlyList<Variable> Variables, IReadOnlyList<AdjacentField> Adjacent, IReadOnlyList<GroupField> Groups, RecordLayout? RecordLayout, Balance? Balance, bool NumericText, bool ArrayOperation = false,
        bool TextComparison = false, bool LiteralEquality = false, bool ExcludedText = false, bool ZeroDivisor = false, string? ZeroDivision = null, bool ComputedPosition = false)
    {
        /// <summary>The calculations that cannot use the type of a field, a parameter or a formula. A stored report can have
        /// them and still prints, so they are no <see cref="Error"/>: an edit asks <see cref="NewTypeProblem"/>.</summary>
        public IReadOnlyList<TypeProblem> TypeProblems { get; init; } = [];

        /// <summary>A number joined with &amp; uses the two-place default numeric format.</summary>
        public bool JoinedNumber { get; init; }

        /// <summary>ToText or CStr has a Number operand. NumericText also includes currency.</summary>
        public bool FormatsNumber { get; init; }

        /// <summary>The variables and parameters that the formula declares itself, in lower case.</summary>
        public IReadOnlyList<string> Declared { get; init; } = [];

        /// <summary>The type of each parameter of a custom function, and 128 more for one that a call can leave out.</summary>
        public IReadOnlyList<int>? ParameterKinds { get; init; }

        /// <summary>The first problem that the formula did not have before the edit.</summary>
        internal TypeProblem? NewTypeProblem(Check? before) =>
            TypeProblems.GroupBy(p => p.Message).Select(g => g.ElementAtOrDefault(before?.TypeProblems.Count(old => old.Message == g.Key) ?? 0)).FirstOrDefault(p => p != null);
    }
    /// <summary>What is wrong, and its line and column as the start of a message.</summary>
    internal sealed record TypeProblem(string Message, string Place);

    /// <summary>Parse each formula in its stored dialect without evaluating it.</summary>
    internal static Check[] CheckFormulas(IReadOnlyList<ReportFormula> checks, IReadOnlyDictionary<string, int>? types = null,
        IReadOnlyDictionary<string, ReportFormula>? functions = null)
    {
        if (checks.Count == 0) return [];
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { rows = Array.Empty<object>(), definitions = new Dictionary<string, ReportFormula>(),
            rules = Array.Empty<Rule>(), reportDate = "2000-01-01", preferInputs = false, checks, types, functions = functions ?? new Dictionary<string, ReportFormula>() }, JsonSerializerOptions.Web);
        if (request.Length > MaxRequestBytes) throw new ArgumentException("The formulas exceed 4 MiB.");
        var result = Call(request, response => response.GetProperty("checks").Deserialize<Check[]>(JsonSerializerOptions.Web)!);
        if (result.Length != checks.Count) throw new InvalidDataException("The formula engine returned an incomplete check.");
        return result;
    }

    // The one order of text in a comparison, a list or a range: trailing spaces do not count, and the culture of
    // the machine does not either. The report's case option decides whether case does.
    internal static int CompareText(string left, string right, bool ignoreCase) =>
        string.Compare(left.TrimEnd(' '), right.TrimEnd(' '), ignoreCase, CultureInfo.InvariantCulture);

    // Each request gets an instance of its own.
    private static T Call<T>(byte[] request, Func<JsonElement, T> read)
    {
        using var instance = new Instance();
        return instance.Call(request, read);
    }

    /// <summary>An instance of the engine for requests that follow each other closely. To start one takes longer than a small formula.</summary>
    internal sealed class Instance : IDisposable
    {
        private readonly Store store;
        private readonly Linker linker;
        private readonly Memory memory;
        private readonly Func<int, int> input;
        private readonly Func<long> calculate;

        internal Instance()
        {
            var runtime = Runtime.Value;
            store = new Store(runtime.Engine);
            store.SetLimits(memorySize: 64 * 1024 * 1024);
            store.Fuel = Fuel;
            linker = new Linker(runtime.Engine);
            linker.DefineFunction("rptstudio", "compare_text",
                (Caller caller, int left, int leftLength, int right, int rightLength, int ignoreCase) =>
                {
                    var text = caller.GetMemory("memory")!;
                    return CompareText(text.ReadString(left, leftLength, Encoding.UTF8), text.ReadString(right, rightLength, Encoding.UTF8), ignoreCase != 0);
                });
            try
            {
                var instance = linker.Instantiate(store, runtime.Module);
                memory = instance.GetMemory("memory")!;
                input = instance.GetFunction<int, int>("input")!;
                calculate = instance.GetFunction<long>("calculate")!;
            }
            catch (WasmtimeException ex) { Dispose(); throw Limit(ex); }
        }

        private const ulong Fuel = 100_000_000;

        private static Exception Limit(WasmtimeException ex) => AtLimit(new InvalidDataException("The formula preview exceeded its execution limits.", ex));

        internal T Call<T>(byte[] request, Func<JsonElement, T> read)
        {
            try
            {
                store.Fuel = Fuel;
                int start = input(request.Length);
                request.CopyTo(memory.GetSpan(start, request.Length));
                long result = calculate();
                int size = (int)result;
                if (size is < 0 or > 4 * 1024 * 1024) throw AtLimit(new InvalidDataException("The formula result exceeds 4 MiB."));
                using var response = JsonDocument.Parse(memory.GetSpan(result >>> 32, size).ToArray());
                if (response.RootElement.TryGetProperty("error", out var error))
                {
                    var failure = new ArgumentException(error.GetString());
                    if (response.RootElement.TryGetProperty("event", out var at)) failure.Data[EventMark] = at.GetInt32();
                    throw failure;
                }
                return read(response.RootElement);
            }
            catch (WasmtimeException ex) { throw Limit(ex); }
        }

        public void Dispose()
        {
            linker.Dispose();
            store.Dispose();
        }
    }

    internal static FormulaPreview Preview(ReportLayout layout, string json, IReadOnlyDictionary<string, JsonElement>? saved = null,
        string? reportPath = null)
    {
        if (Encoding.UTF8.GetByteCount(json) > 256 * 1024) throw new ArgumentException("Use a preview row of 256 KiB or less.");
        using var data = JsonDocument.Parse(json);
        if (data.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("Use one JSON object for the preview row.");
        var row = data.RootElement;
        JsonElement supplied = default;
        PrintClock clock;
        var read = DataClock.At(DateTime.Now);
        if (row.TryGetProperty("row", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object &&
            row.EnumerateObject().Count() > 1 &&
            row.EnumerateObject().All(p => p.Name is "row" or "reportDate" or "reportTime" or "dataDate" or "dataTime" or "parameters"))
        {
            read = DataClock.Read(row, DateTime.Now);
            clock = PrintClock.Read(row, layout.FixedPrintClock);
            row.TryGetProperty("parameters", out supplied);
            row = wrapped;
        }
        else clock = PrintClock.Read(stored: layout.FixedPrintClock);
        var values = new SpecialFieldValues(read, layout.Summary, reportPath);
        layout = PlacedSpecialFields.Project(layout, layout.ParentParameters == null ? values : values.ForSubreport());
        layout.Inputs?.CheckRowAnswers(row);
        if (saved?.Count > 0 || supplied.ValueKind != JsonValueKind.Undefined)
        {
            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in row.EnumerateObject())
                if (!fields.TryAdd(field.Name, field.Value)) throw new ArgumentException($"Duplicate input field '{field.Name}'.");
            if (supplied.ValueKind != JsonValueKind.Undefined)
            {
                if (supplied.ValueKind != JsonValueKind.Object) throw new ArgumentException("Supply preview parameters as a JSON object.");
                foreach (var parameter in supplied.EnumerateObject())
                {
                    if (!layout.Parameters.Any(p => p.Name.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException($"Unknown preview parameter '{parameter.Name}'.");
                    layout.Inputs?.Prompts.GetValueOrDefault(parameter.Name)?.CheckAnswer(parameter.Value);
                    if (!fields.TryAdd("?" + parameter.Name, parameter.Value)) throw new ArgumentException($"Duplicate preview parameter '{parameter.Name}'.");
                }
            }
            if (saved != null)
                foreach (var item in saved) fields.TryAdd(item.Key, item.Value);
            row = JsonSerializer.SerializeToElement(fields);
        }
        var rules = new List<Rule>();
        var diagnostics = PlacedSpecialFields.Warnings(layout).ToList();
        var byText = layout.Formulas.Values.ToLookup(f => f.Text);
        void Condition(string id, string? condition, string? field = null)
        {
            if (!string.IsNullOrWhiteSpace(condition))
                rules.Add(new(id, byText[condition].FirstOrDefault() ?? new(condition, layout.BasicConditions.Contains(condition)), field));
        }
        for (int i = 0; i < layout.Sections.Count; i++)
        {
            var section = layout.Sections[i];
            var sectionSuppress = section.StoredFormatRules?.FirstOrDefault(r => r.Property == "SectionSuppress");
            if (sectionSuppress != null) rules.Add(new($"s{i}", sectionSuppress.Expression));
            else Condition($"s{i}", section.SuppressFormula);
            var sectionBack = section.StoredFormatRules?.FirstOrDefault(r => r.Property == "SectionBackColor");
            if (sectionBack != null) rules.Add(new($"sb{i}", sectionBack.Expression));
            else Condition($"sb{i}", section.BackColorFormula);
            if (section.StoredFormatRules != null)
            {
                foreach (var secRule in section.StoredFormatRules.Where(r => r.Property is
                    "KeepSectionTogether" or "SuppressBlankSection" or "ResetPageNumberAfter" or "PrintAtBottom" or "Underlay"))
                    rules.Add(new($"sf{i}/{secRule.Property}", secRule.Expression));
            }
            for (int j = 0; j < section.Objects.Count; j++)
            {
                var obj = section.Objects[j];
                if (!string.IsNullOrWhiteSpace(obj.SuppressFormula))
                    rules.Add(new($"h{i}/{j}", obj.StoredSuppression ?? byText[obj.SuppressFormula].FirstOrDefault() ??
                        new(obj.SuppressFormula, obj.SuppressSyntax == "Basic" || obj.SuppressSyntax == null && layout.BasicConditions.Contains(obj.SuppressFormula)), obj.Binding));
                foreach (var rule in obj.AppliedFormatRules)
                    if (obj.GridId == null || !FormatProperties.IsNumericFormatProperty(rule.Property) &&
                        !FormatProperties.IsTemporalFormatProperty(rule.Property) && rule.Property != "BooleanOutput")
                        rules.Add(new($"f{i}/{j}/{rule.Property}", rule.Expression, obj.Binding));
                if (obj.GridId == null && obj.NumberDisplay is { HasDynamicFormulas: true } dynamicNumber)
                {
                    if (dynamicNumber.Currency is { HasFormulas: true } currency)
                    {
                        if (currency.SymbolFormula is { } symbolFormula && !obj.AppliedFormatRules.Any(r => r.Property == "CurrencySymbol"))
                            rules.Add(new($"cs{i}/{j}", symbolFormula, obj.Binding));
                        if (currency.SymbolTypeFormula is { } typeFormula && !obj.AppliedFormatRules.Any(r => r.Property == "CurrencySymbolType"))
                            rules.Add(new($"ct{i}/{j}", typeFormula, obj.Binding));
                        if (currency.SymbolPositionFormula is { } posFormula && !obj.AppliedFormatRules.Any(r => r.Property == "CurrencyPosition"))
                            rules.Add(new($"cp{i}/{j}", posFormula, obj.Binding));
                    }
                    foreach (var ext in dynamicNumber.ExtendedFormulas)
                        if (!obj.AppliedFormatRules.Any(r => r.Property == ext.Property))
                            rules.Add(new($"ext{i}/{j}/{ext.Property}", ext.Formula, obj.Binding));
                }
                if (obj.GridId == null && obj.BooleanDisplay is { OutputFormatFormula: { } boolFormula } &&
                    !obj.AppliedFormatRules.Any(r => r.Property == "BooleanOutput"))
                    rules.Add(new($"bo{i}/{j}", boolFormula, obj.Binding));
                if (obj.GridId == null && obj.TemporalDisplay is { HasFormulas: true } tempDisplay)
                {
                    foreach (var tf in tempDisplay.Formulas)
                        if (!obj.AppliedFormatRules.Any(r => r.Property == tf.Property))
                            rules.Add(new($"tmp{i}/{j}/{tf.Property}", tf.Formula, obj.Binding));
                }
                if (obj.Kind == "Field" && obj.GridId == null && obj.Binding is { Length: > 0 } field)
                {
                    string expression = "{" + field + "}";
                    if (obj.PlacedFunction.HasValue && obj.TemporalFormat is { } pattern && obj.TemporalDisplay == null)
                        expression = "ToText(" + expression + ", \"" + pattern.Replace("\"", "\"\"") + "\")";
                    rules.Add(new($"v{i}/{j}", new(expression), field));
                }
                else if (obj.OnDemandCaption is { } caption)
                    rules.Add(new($"v{i}/{j}", caption));
            }
        }
        NativeParameterPrompt.RequireAnswers(layout, row.EnumerateObject().Select(p => p.Name), rules.Select(r => r.Formula));
        var bound = layout.Inputs?.Bind(row) ?? row;
        var selections = bound.EnumerateObject().Where(f => f.Name.StartsWith('?')).ToDictionary(f => f.Name, f => f.Value, StringComparer.OrdinalIgnoreCase);
        var results = rules.Count == 0 ? [] : EvaluateRows([bound], layout.Formulas, rules, clock, false,
            layout.Parameters.Select(p => p.Name).ToArray(), layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0];
        bool Hidden(string id, string name, bool fallback)
        {
            if (!results.TryGetValue(id, out var answer)) return fallback;
            if (answer.Default) return fallback;
            if (answer.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) return answer.Value.GetBoolean();
            diagnostics.Add(name + " visibility: " + (answer.Error ?? "expected a Boolean result"));
            return fallback;
        }
        string? ColorOf(string id, string label)
        {
            if (!results.TryGetValue(id, out var answer)) return null;
            if (TryDecodeColor(answer, out var color, out var error)) return color;
            diagnostics.Add(label + ": " + error);
            return null;
        }
        var sections = layout.Sections.Select((s, i) =>
        {
            if (s.StoredFormatRules != null)
            {
                foreach (var secRule in s.StoredFormatRules.Where(r => r.Property is
                    "KeepSectionTogether" or "SuppressBlankSection" or "ResetPageNumberAfter" or "PrintAtBottom" or "Underlay"))
                {
                    if (!results.TryGetValue($"sf{i}/{secRule.Property}", out var secAns)) continue;
                    try { _ = FormatResult.Value(secRule.Property, secAns); }
                    catch (ArgumentException ex) { diagnostics.Add(s.Name + " " + secRule.Label + ": " + ex.Message); }
                }
            }
            return new PreviewSection(Hidden($"s{i}", s.Name, s.Suppressed),
            s.Objects.Select((o, j) =>
            {
                string? text = null;
                results.TryGetValue($"v{i}/{j}", out var fieldAnswer);
                if (o.PlacedParameter is { } placed && selections.TryGetValue("?" + placed.Prompt.Name, out var selected))
                    text = placed.Text(selected);
                else if (fieldAnswer != null)
                {
                    if (fieldAnswer.Error == null) text = fieldAnswer.Value.ToString();
                    else diagnostics.Add((o.Name.Length == 0 ? o.Text : o.Name) + ": " + fieldAnswer.Error);
                }
                string label = o.Name.Length == 0 ? o.Kind : o.Name;
                string? color = ColorOf($"f{i}/{j}/FontColor", label + " font color");
                string? bg = ColorOf($"f{i}/{j}/BackColor", label + " background color");
                bool? bold = null, italic = null;
                if (results.TryGetValue($"f{i}/{j}/FontStyle", out var styleAnswer))
                {
                    if (!TryDecodeFontStyle(styleAnswer, out bold, out italic, out var err))
                        diagnostics.Add(label + " font style: " + err);
                }
                var styles = new Dictionary<string,string>();
                if (o.LinkFormat?.ToolTip is { Length: > 0 } tip) styles["ToolTip"] = tip;
                if (o.LinkFormat?.Address(o.LinkFormat.Target) is string address) styles["Hyperlink"] = address;
                var numberOverrides = new NumberFormatOverrides();
                bool invalidNumber = false;
                if (results.TryGetValue($"cs{i}/{j}", out var symResult))
                {
                    if (symResult.Error != null) { invalidNumber = true; diagnostics.Add(label + " Currency symbol: " + symResult.Error); }
                    else if (!symResult.Default)
                    {
                        try { numberOverrides.CurrencySymbol = FormatResult.CurrencySymbol(symResult.Value); }
                        catch (ArgumentException ex) { invalidNumber = true; diagnostics.Add(label + " Currency symbol: " + ex.Message); }
                    }
                }
                if (results.TryGetValue($"ct{i}/{j}", out var typeResult))
                {
                    if (typeResult.Error != null) { invalidNumber = true; diagnostics.Add(label + " Currency symbol type: " + typeResult.Error); }
                    else if (!typeResult.Default && typeResult.Value.ValueKind != JsonValueKind.Null)
                    {
                        if (FormatResult.CurrencySymbolType(typeResult.Value) is { } t) numberOverrides.CurrencySymbolType = t;
                        else { invalidNumber = true; diagnostics.Add(label + " Currency symbol type: Expected 0 (No currency symbol), 1 (Fixed), or 2 (Floating)."); }
                    }
                }
                if (results.TryGetValue($"cp{i}/{j}", out var posResult))
                {
                    if (posResult.Error != null) { invalidNumber = true; diagnostics.Add(label + " Currency symbol position: " + posResult.Error); }
                    else if (!posResult.Default && posResult.Value.ValueKind != JsonValueKind.Null)
                    {
                        if (FormatResult.CurrencyPosition(posResult.Value) is { } p) numberOverrides.CurrencyPosition = p;
                        else { invalidNumber = true; diagnostics.Add(label + " Currency symbol position: Expected 0 ($-123), 1 (-$123), 2 (-123$ / (123)$), or 3 (-123$ / (123$))."); }
                    }
                }
                string? displayString = null, numberText = null, booleanText = null, temporalText = null;
                bool hasNumberRule = false, invalidBoolean = false, invalidTemporal = false;
                int? booleanOutputOverride = null;
                var temporalOverrides = new TemporalFormatOverrides();
                void ApplyNumericProperty(string prop, string decoded)
                {
                    if (prop == "DecimalPlaces") numberOverrides.Decimals = int.Parse(decoded, CultureInfo.InvariantCulture);
                    else if (prop == "Rounding") numberOverrides.RoundPlaces = int.Parse(decoded, CultureInfo.InvariantCulture);
                    else if (prop == "Zero") numberOverrides.SuppressZero = decoded == "true";
                    else if (prop == "Negative") numberOverrides.Negative = int.Parse(decoded, CultureInfo.InvariantCulture);
                    else if (prop == "Thousands") numberOverrides.Thousands = decoded == "true";
                    else if (prop == "LeadingZero") numberOverrides.LeadingZero = decoded == "true";
                    else if (prop == "ThousandsSymbol") numberOverrides.ThousandsSymbol = decoded;
                    else if (prop == "DecimalSymbol") numberOverrides.DecimalSymbol = decoded;
                    else if (prop == "CurrencySymbol") numberOverrides.CurrencySymbol = decoded;
                    else if (prop == "CurrencySymbolType") numberOverrides.CurrencySymbolType = int.Parse(decoded, CultureInfo.InvariantCulture);
                    else if (prop == "CurrencyPosition") numberOverrides.CurrencyPosition = int.Parse(decoded, CultureInfo.InvariantCulture);
                    else if (prop == "DisplayReverseSign") numberOverrides.ReverseSign = decoded == "true";
                    else if (prop == "OneCurrencySymbolPerPage") { }
                }
                if (o.NumberDisplay is { HasExtendedFormulas: true } numWithExt)
                {
                    foreach (var ext in numWithExt.ExtendedFormulas)
                    {
                        if (!results.TryGetValue($"ext{i}/{j}/{ext.Property}", out var extResult)) continue;
                        hasNumberRule = true;
                        try
                        {
                            var decoded = FormatResult.Value(ext.Property, extResult);
                            if (decoded != null) ApplyNumericProperty(ext.Property, decoded);
                        }
                        catch (ArgumentException ex)
                        {
                            invalidNumber = true;
                            diagnostics.Add(label + " " + ext.Label + ": " + ex.Message);
                        }
                    }
                }
                if (results.TryGetValue($"bo{i}/{j}", out var boResult))
                {
                    try
                    {
                        var decoded = FormatResult.Value("BooleanOutput", boResult);
                        if (decoded != null) booleanOutputOverride = int.Parse(decoded, CultureInfo.InvariantCulture);
                    }
                    catch (ArgumentException ex)
                    {
                        invalidBoolean = true;
                        diagnostics.Add(label + " Display: " + ex.Message);
                    }
                }
                if (o.TemporalDisplay is { HasFormulas: true } tempWithRules)
                {
                    foreach (var tf in tempWithRules.Formulas)
                    {
                        if (!results.TryGetValue($"tmp{i}/{j}/{tf.Property}", out var tfResult)) continue;
                        try
                        {
                            var decoded = FormatResult.Value(tf.Property, tfResult);
                            if (decoded != null) temporalOverrides.ApplyDecoded(tf.Property, decoded);
                        }
                        catch (ArgumentException ex)
                        {
                            invalidTemporal = true;
                            diagnostics.Add(label + " " + tf.Label + ": " + ex.Message);
                        }
                    }
                }
                foreach (var rule in o.AppliedFormatRules)
                {
                    if (rule.Property is "FontStyle" or "FontColor" or "BackColor" || !results.TryGetValue($"f{i}/{j}/{rule.Property}", out var result)) continue;
                    try
                    {
                        bool isNumberRule = FormatProperties.IsNumericFormatProperty(rule.Property);
                        if (isNumberRule) hasNumberRule = true;
                        var decoded = FormatResult.Value(rule.Property,result);
                        if (decoded == null) continue;
                        if (rule.Property == "DisplayString") displayString = decoded;
                        else if (isNumberRule) ApplyNumericProperty(rule.Property, decoded);
                        else if (rule.Property == "BooleanOutput") booleanOutputOverride = int.Parse(decoded, CultureInfo.InvariantCulture);
                        else if (FormatProperties.IsTemporalFormatProperty(rule.Property)) temporalOverrides.ApplyDecoded(rule.Property, decoded);
                        else if (rule.Property == "Hyperlink")
                        {
                            if (o.LinkFormat?.Address(decoded) is string link) styles["Hyperlink"] = link;
                            else styles.Remove("Hyperlink");
                        }
                        else styles[rule.Property] = decoded;
                    }
                    catch (ArgumentException ex)
                    {
                        if (FormatProperties.IsNumericFormatProperty(rule.Property)) invalidNumber = true;
                        if (rule.Property == "BooleanOutput") invalidBoolean = true;
                        if (FormatProperties.IsTemporalFormatProperty(rule.Property)) invalidTemporal = true;
                        diagnostics.Add(label + " " + rule.Label + ": " + ex.Message);
                    }
                }
                if (!invalidNumber && o.NumberDisplay is { } nd &&
                    (numberOverrides.HasAnyValue || nd.NeedsStaticOverride ||
                     hasNumberRule && (nd.HasDynamicFormulas || nd.DefaultRoundPlaces < nd.DefaultDecimals)) &&
                    fieldAnswer?.Value is { ValueKind: JsonValueKind.Number } raw && raw.TryGetDecimal(out var amount))
                    numberText = nd.Format(amount, numberOverrides, o.NumberPattern, o.NumberLanguage);
                if (!invalidBoolean && o.BooleanDisplay is { NeedsFormatting: true } bd &&
                    fieldAnswer?.Value is { ValueKind: JsonValueKind.True or JsonValueKind.False } rawBool)
                    booleanText = bd.Format(rawBool.GetBoolean(), booleanOutputOverride);
                if (!invalidTemporal && o.TemporalDisplay is { } td &&
                    fieldAnswer != null && TemporalDisplay.TryExtract(fieldAnswer, out var dt))
                    temporalText = td.Format(dt, temporalOverrides, o.NumberLanguage);
                return new PreviewObject(Hidden($"h{i}/{j}", o.Name, o.Suppressed), displayString ?? numberText ?? booleanText ?? temporalText ?? text, color, bg, bold, italic, styles.Count > 0 ? styles : null);
            }).ToArray(), ColorOf($"sb{i}", s.Name + " background color"));
        }).ToArray();
        return new(sections, diagnostics.Distinct().ToArray());
    }
}
