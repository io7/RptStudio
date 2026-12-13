using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// Collect the placements that survived pagination, including each linked subreport instance.
// Shared variables span the print job. Globals belong to one main report or linked child invocation.
internal sealed class PrintVariables
{
    private sealed record Scope(string Stem, ReportDefinition Definition, ReportLayout Layout);
    private sealed record Formula(Scope Scope, string Name, ReportFormula Source, FormulaEngine.Check Check,
        PrintConditionalFormats.ConditionalCell? Cell = null, PrintConditionalFormats.PrintCondition? Condition = null, PrintDrilldowns.TabField? Tab = null)
    {
        internal string[] Dependencies { get; set; } = [];
        // Every named formula this script evaluates at its print position, callees first, and its direct calls.
        // Check then also holds their variables, identifiers and inputs. Own is the check of the caller's text alone.
        internal Helper[] Helpers { get; init; } = [];
        internal string[] Callees { get; init; } = [];
        internal FormulaEngine.Check? OwnCheck { get; init; }
        internal FormulaEngine.Check Own => OwnCheck ?? Check;
        // Why print preview cannot run the formulas this one calls.
        internal string? CallError { get; init; }
        internal bool EmbeddedValue => Condition?.Property == PrintTextElements.PrintedValue;
    }
    // A named formula called for its value. SP40 evaluates it once in each section and record, even
    // when the branch that references it is skipped. It can also have a placement in another band.
    private sealed record Helper(string Name, ReportFormula Source, FormulaEngine.Check Check, string[] Callees);
    private sealed record HelperScript(int Script, string[] Callees, bool CanRedisplay);
    private sealed record Calls(HelperScript[] Helpers, string[] Callees);
    private sealed record VariableKey(string? Report, string Name);
    private sealed record Placement(int[] Scripts, Input[] Inputs, bool ChildInstance, bool Ordered, bool NeedsRecord, int Section, string[] After)
    {
        internal int[][] Prerequisites { get; set; } = [];
        internal bool AfterDetailValues { get; init; }
        internal bool RepeatedValue { get; init; }
        internal bool Suppressed { get; init; }
        internal PrintConditionalFormats.PrintCondition? DuplicateRule { get; init; }
        // SAP evaluates main-report page header readers after the page's first group header or Details section.
        internal bool HeaderReader { get; set; }
        internal int SectionRow { get; init; } = -1;
        internal int NativeOrder { get; init; } = -1;
        internal bool HasRowNumber { get; init; }
        // A Details field with one symbol per page whose section a Suppress formula can hide: the field reads its record
        // number and whether the page breaks after the record (see CountHiddenRecords).
        internal bool HiddenRecords { get; init; }
        internal bool MainDetail { get; init; }
        internal bool SymbolBeforeDetailsOnly { get; init; }
        // The place of the field's row among its table's rows in print order (see SectionMark), or -1.
        internal int SectionOrder { get; init; } = -1;
        // Earlier report-header placements and pure fields contribute to the value shown in the page header. A header
        // field that writes through a called formula moves with the readers only while it is a header reader itself.
        internal bool PassesHeader { get; init; }
        internal bool PassedByHeader => PassesHeader || HeaderReader;
        // The called formulas run once for this report section and record: each script with its own callees.
        internal int Band { get; init; } = -1;
        internal Dictionary<int, Calls> CallsByScript { get; init; } = [];
        internal IEnumerable<HelperScript> Helpers => CallsByScript.Values.SelectMany(call => call.Helpers);
        // The field changes nothing itself. It can show a later evaluation of a formula it calls.
        internal bool LateDisplay { get; init; }
    }
    private sealed record Occurrence(PageItem Item, int Placement, int Instance, int Page, int Row, int RecordCount, Dictionary<string, object?> Values,
        bool BreakAfter = false, bool SymbolUsedByDetails = false);
    // A printed row of a group header, Details or group footer section: its report scope and subreport instance, its place
    // among the table's rows in print order (group headers outermost first, Details, group footers innermost first), its
    // record number and page, and whether a page break follows it.
    private sealed record SectionMark(int Scope, int Instance, int Order, int Row, int Page, bool BreakAfter);

    private static string? ValueSource(ReportObject obj) => obj switch
    {
        FieldObject field => field.FieldName,
        SubreportObject { OnDemand: true } sub => sub.OnDemandCaptionFormula,
        _ => null
    };

    // On an empty report no record exists to carry the value of an implicit constant to its heading.
    private static bool BeforeRecords(Formula f) => f.Condition == null && (f.Check.Identifiers.Contains("beforereadingrecords") ||
        ReadTimeFormulas.ConstantGlobalArray(f.Check));
    private static IEnumerable<VariableKey> Variables(Formula formula, bool assignedOnly = false) => formula.Check.Variables
        .Where(v => !assignedOnly || v.Assigned).Select(v => new VariableKey(v.Scope == 0 ? null : formula.Scope.Stem, v.Name.ToUpperInvariant()));

    // The formulas a script names for their value, in source order. Previous, Next, GroupName,
    // EvaluateAfter and summaries use a formula in another way.
    private static IEnumerable<string> Plain(FormulaEngine.Check check)
    {
        var ordered = check.References.Where(r => r.After).Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return check.References.Where(r => r.Name.StartsWith('@') && !r.After && r.Summary == null && !ordered.Contains(r.Name))
            .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > check.Adjacent.Count(a => a.Name.Equals(g.Key, StringComparison.OrdinalIgnoreCase)) +
                check.Groups.Count(a => a.Name.Equals(g.Key, StringComparison.OrdinalIgnoreCase)))
            .Select(g => g.Key[1..]);
    }

    internal static bool UsesPage(FormulaEngine.Check check) =>
        check.Identifiers.Any(id => id is "pagenumber" or "totalpagecount" or "pagenofm");

    internal static bool UsesRecord(FormulaEngine.Check check) =>
        check.Groups.Count != 0 || check.Adjacent.Count != 0 || check.Identifiers.Any(id => id is "recordnumber" or "onfirstrecord" or "onlastrecord" or "groupnumber");

    internal static bool UsesSelectionText(FormulaEngine.Check check) =>
        check.Identifiers.Any(id => id is "recordselection" or "groupselection");

    internal static bool MayUseSelectionText(string source) => source.Contains("recordselection", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("groupselection", StringComparison.OrdinalIgnoreCase);

    // The bound parameter belongs to this child placement. The record prepass only has the report defaults.
    private static bool NeedsBoundSelection(Formula formula) => UsesSelectionText(formula.Check) &&
        (formula.Tab != null || UsesPage(formula.Check) || formula.Scope.Stem != "Report" && formula.Check.References.Any(r => r.Name.StartsWith('?')));

    internal static bool MayUsePrintState(string source) => source.Contains("whileprintingrecords", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("pagenumber", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("groupname", StringComparison.OrdinalIgnoreCase) || source.Contains("groupnumber", StringComparison.OrdinalIgnoreCase) || source.Contains("previous", StringComparison.OrdinalIgnoreCase) || source.Contains("next", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("recordnumber", StringComparison.OrdinalIgnoreCase) || source.Contains("onfirstrecord", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("onlastrecord", StringComparison.OrdinalIgnoreCase) || source.Contains("totalpagecount", StringComparison.OrdinalIgnoreCase) || source.Contains("pagenofm", StringComparison.OrdinalIgnoreCase) || source.Contains("var", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("global", StringComparison.OrdinalIgnoreCase) || source.Contains("shared", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("evaluateafter", StringComparison.OrdinalIgnoreCase) || source.Contains("beforereadingrecords", StringComparison.OrdinalIgnoreCase) || MayUseSelectionText(source);

    private static HashSet<string> PlacedSources(ReportDefinition report) => report.Sections.SelectMany(s => s.Objects)
        .Select(ValueSource).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    // A field can also use print state through the named formulas its text references, directly or through another one.
    // SP40 runs bare {@HiddenUpdate} and {@Bridge} -> {@HiddenUpdate} at the field's print position. A read-time
    // formula keeps its own pass, so it does not make the field a print formula.
    internal static bool MayUsePrintState(ReportDefinition report, ReportLayout layout, string source)
    {
        if (MayUsePrintState(source)) return true;
        if (!source.Contains("{@", StringComparison.Ordinal)) return false;
        var placed = PlacedSources(report);
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(source);
        while (pending.TryDequeue(out var text))
            foreach (var (name, formula) in layout.Formulas)
            {
                if (!text.Contains("{@" + name + "}", StringComparison.OrdinalIgnoreCase) || !named.Add(name) ||
                    placed.Contains("@" + name) && !ExplicitPrintFormula(formula) ||
                    formula.Text.Contains("whilereadingrecords", StringComparison.OrdinalIgnoreCase) ||
                    formula.Text.Contains("beforereadingrecords", StringComparison.OrdinalIgnoreCase)) continue;
                if (MayUsePrintState(formula.Text)) return true;
                pending.Enqueue(formula.Text);
            }
        return false;
    }

    // A placed formula explicitly assigned to the print pass can also be evaluated from another band.
    // Other placed formulas keep their existing read-time or ordered-value bindings.
    private static bool ExplicitPrintFormula(ReportFormula source) => source.Text.Contains("whileprintingrecords", StringComparison.OrdinalIgnoreCase);

    // The field's own check with the variables and identifiers of the named formulas it calls, as print preview
    // runs them inside the field. A call that print preview cannot run leaves the own check and the field's former route.
    internal static FormulaEngine.Check WithCalledFormulas(ReportDefinition report, ReportLayout layout, FormulaEngine.Check own, ReadTimeFormulas? reading)
    {
        var placed = PlacedSources(report);
        bool ReadColumn(string name) => reading?.Columns.ContainsKey("@" + name) == true;
        bool Callable(string name) => !ReadColumn(name) && layout.Formulas.TryGetValue(name, out var f) && (!placed.Contains("@" + name) || ExplicitPrintFormula(f));
        var closure = new List<FormulaEngine.Check>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = Plain(own).Where(Callable).ToArray();
        while ((names = names.Where(visited.Add).ToArray()).Length > 0)
        {
            var checks = FormulaEngine.CheckFormulas(names.Select(name => layout.Formulas[name]).ToArray(), functions: layout.Functions);
            if (checks.Any(check => UnsupportedCall(check) != null || Plain(check).Any(name => !ReadColumn(name) && !Callable(name)))) return own;
            closure.AddRange(checks);
            names = checks.SelectMany(Plain).Where(Callable).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return closure.Count == 0 ? own : own with
        {
            Identifiers = own.Identifiers.Union(closure.SelectMany(check => check.Identifiers)).ToArray(),
            Calls = own.Calls.Union(closure.SelectMany(check => check.Calls)).ToArray(),
            Variables = own.Variables.Concat(closure.SelectMany(check => check.Variables)).Distinct().ToArray()
        };
    }

    // These shapes need an evaluation phase or a value that the caller's print event does not have.
    private static string? UnsupportedCall(FormulaEngine.Check check)
    {
        if (check.Error != null) return $"{check.Error}";
        if (check.Identifiers.Any(id => id is "beforereadingrecords" or "whilereadingrecords"))
            return "a formula that a field calls at print time cannot use BeforeReadingRecords or WhileReadingRecords.";
        if (check.Adjacent.Count != 0 || check.Groups.Count != 0)
            return "print preview cannot give Previous, Next or GroupName values to a formula that a field calls.";
        if (check.References.Any(r => r.After || r.Summary != null))
            return "print preview cannot give EvaluateAfter or summary values to a formula that a field calls.";
        return null;
    }
    private sealed record Input(string Name, string Expression, string Type, string? EmptyRecord = null, object? Constant = null);
    private const string Marker = "RptVariable";
    private sealed record DateInput(string date);
    private const string PlacedNumber = "\u0002PlacedNumber";
    private const string PlacedBoolean = "\u0002PlacedBoolean";
    private const string PlacedTemporal = "\u0002PlacedTemporal";
    private const string SuppressedCell = "\u0002SuppressedCell";
    private readonly string prefix = Marker + Guid.NewGuid().ToString("N") + "|";
    internal static bool IsMarked(string? tooltip) => tooltip?.StartsWith("=\"" + Marker, StringComparison.Ordinal) == true;
    private readonly List<FormulaEngine.PrintScript> scripts = [];
    private readonly List<ReportLayout> layouts = [];
    private readonly List<Placement> placements = [];
    private readonly Dictionary<int, int[]> initializers = [];
    private readonly HashSet<(string Stem, string Name)> evaluatedFields = [];
    private readonly HashSet<int> tabScripts = [];
    private readonly HashSet<int> savedLayoutDefaults = [];
    // Stored settings use the field's default on every record.
    private readonly HashSet<int> staticScripts = [];
    private const int StaticResult = -1;
    // One symbol per page formulas, with the name of their field.
    private readonly Dictionary<int, string> oneSymbolScripts = [];
    private static readonly JsonElement DefaultAttribute = JsonDocument.Parse("{\"default\":true}").RootElement.Clone();
    private readonly Dictionary<int, ObjectLinkFormat> hyperlinkScripts = [];
    private readonly Dictionary<int, bool> dropShadowDefaults = [];
    private readonly Dictionary<int, LayoutObject> numberFormats = [];
    private readonly Dictionary<int, LayoutObject> booleanFormats = [];
    private readonly Dictionary<int, LayoutObject> temporalFormats = [];
    private readonly Dictionary<int, PrintTextElements.ElementStyle> textElements = [];
    private readonly HashSet<(int Scope, string Name)> embeddedNames = [];
    private readonly Dictionary<(int Scope, string Name), int> helperScripts = [];
    // The scope whose group header and Details rows set the page header's evaluation boundary, and how many such rows it has.
    private int headerScope = -1;
    private int headerBands;
    private readonly HashSet<int> mainDetailRows = [];
    private PrintDrilldowns? drilldowns;
    private int mainScope = -1;
    private IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading;
    private readonly Dictionary<int, (ReadTimeFormulas Plan, int ScriptOffset)> readingScopes = [];
    private IReadOnlyDictionary<string, object?>? rangeParameters;
    private string? pageLabel;

    internal bool Evaluates(string stem, string name) => evaluatedFields.Contains((stem, name.TrimStart('@').ToUpperInvariant()));

    internal static PrintVariables? Mark(ReportDefinition report, ReportLayout? layout, ref string main,
        Dictionary<string, string>? children, PrintConditionalFormats.Plan? formats, List<string> warnings, IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, PrintDrilldowns? drilldowns,
        IReadOnlyDictionary<string, object?>? rangeParameters = null)
    {
        var plan = MarkScripts(report, layout, ref main, children, formats, warnings, reading, drilldowns, rangeParameters);
        // The engine evaluates body text while laying out rows. TotalPages is
        // still 1 there, even in a report footer. Page bands already have the
        // final count. Mark only the converter's native Page N of M expression.
        if (!main.Contains("Globals!TotalPages", StringComparison.Ordinal)) return plan;
        var doc = XDocument.Parse(main, LoadOptions.PreserveWhitespace);
        var ns = doc.Root!.Name.Namespace;
        var body = doc.Root.Element(ns + "Body");
        if (body == null) return plan;
        const string native = "=\"Page \" & Globals!PageNumber & \" of \" & Globals!TotalPages";
        var labels = body.Descendants(ns + "Textbox").Where(t =>
            t.Element(ns + "Value")?.Value == native && t.Element(ns + "Bookmark") == null).ToArray();
        if (labels.Length == 0) return plan;
        plan ??= new PrintVariables();
        plan.pageLabel = "RptStudioPageLabel" + Guid.NewGuid().ToString("N");
        foreach (var label in labels) label.SetElementValue(ns + "Bookmark", plan.pageLabel);
        main = doc.ToString(SaveOptions.DisableFormatting);
        return plan;
    }

    private static PrintVariables? MarkScripts(ReportDefinition report, ReportLayout? layout, ref string main,
        Dictionary<string, string>? children, PrintConditionalFormats.Plan? formats, List<string> warnings,
        IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, PrintDrilldowns? drilldowns,
        IReadOnlyDictionary<string, object?>? rangeParameters)
    {
        if (layout == null) return null;
        var candidates = new List<Formula>();
        var keptCallers = new List<Formula>();
        Collect(new("Report", report, layout));
        // A format formula that stays in the report runs its called formulas without print state. When they write a
        // variable that a print formula shares, that formula would print values without the writes. Report the call
        // and leave the linked formulas out. The format formula itself keeps its report result.
        candidates.AddRange(keptCallers.Where(rule => Variables(rule, assignedOnly: true).Any(variable =>
            candidates.Any(other => Variables(other).Contains(variable)))).ToArray());
        ReadTimeFormulas? ReadPass(Scope scope) => reading?.GetValueOrDefault(scope.Layout);
        var users = candidates.SelectMany(f => Variables(f).Select(variable => (variable, formula: f)))
            .ToLookup(pair => pair.variable, pair => pair.formula);
        var active = users.Where(group => group.Key.Report == null || group.Any(f =>
                f.Condition != null || UsesRecord(f.Check) || f.Scope.Stem == "Report" && UsesPage(f.Check) ||
                ReadPass(f.Scope)?.UsesGlobal(group.Key.Name) == true ||
                f.Check.Balance == null && f.Check.Identifiers.Contains("whileprintingrecords")))
            .Select(group => group.Key).ToHashSet();
        var beforeFields = candidates.Where(BeforeRecords).Select(f => (f.Scope, f.Name.ToUpperInvariant())).ToHashSet();
        foreach (var formula in candidates)
            formula.Dependencies = formula.Check.References.Where(r => r.Name.StartsWith('@') &&
                (r.After || beforeFields.Contains((formula.Scope, r.Name[1..].ToUpperInvariant()))) &&
                ReadPass(formula.Scope)?.Columns.ContainsKey(r.Name) != true)
                .Select(r => r.Name[1..]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool UsesPrintRange(Formula f) => f.Scope.Stem == "Report" && rangeParameters != null &&
            f.Check.Identifiers.Contains("whileprintingrecords") &&
            f.Check.References.Any(r => r.Name.StartsWith('?') && rangeParameters.ContainsKey(r.Name[1..]));
        // Summaries and running totals have their own evaluation passes.
        static bool WithoutTotals(Formula f) => f.Check.References.All(r => r.Summary == null && !r.Name.StartsWith('#'));
        // A child can span several pages while the last parent row stays the
        // same. Re-evaluate PageNumber for each occurrence of its page footer.
        var footerFields = report.Sections.Where(s => s.Type == SectionType.PageFooter)
            .SelectMany(s => s.Objects).OfType<FieldObject>().Select(o => o.FieldName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var displayedSources = candidates.Where(f => f.Condition?.UsesPrintedField == true)
            .Select(f => (f.Scope, f.Condition!.Field![1..].ToUpperInvariant())).ToHashSet();
        var duplicateSources = candidates.Where(f => f.Condition is { Property: "SuppressDuplicate", Field: { } field } && field.StartsWith('@'))
            .Select(f => (f.Scope, f.Condition!.Field![1..].ToUpperInvariant())).ToHashSet();
        var ordered = candidates.Where(f => UsesPrintClock(f.Check, f.Source, f.Scope.Layout) ||
            f.Condition?.Property == "SuppressDuplicate" || f.Condition?.NumberField != null || f.Condition?.BooleanField != null || f.Condition?.TemporalField != null || f.EmbeddedValue || f.Condition?.UsesPrintedField == true ||
            f.Condition == null && displayedSources.Contains((f.Scope, f.Name.ToUpperInvariant())) ||
            f.Condition == null && f.Check.Identifiers.Contains("whileprintingrecords") && duplicateSources.Contains((f.Scope, f.Name.ToUpperInvariant())) || f.Dependencies.Length > 0 || BeforeRecords(f) || NeedsBoundSelection(f) || UsesPrintRange(f) ||
            f.Condition != null && ReadPass(f.Scope)?.ReadsStoredValue(f.Check, f.Condition.Field) == true ||
            f.Tab != null && (f.Check.Variables.Count > 0 || UsesPage(f.Check) || UsesRecord(f.Check)) ||
            UsesRecord(f.Check) && WithoutTotals(f) ||
            f.Scope.Stem == "Report" && UsesPage(f.Check) && (f.Condition != null ||
                WithoutTotals(f) && (f.Check.Identifiers.Any(id => id is "pagenofm" or "totalpagecount") ||
                    footerFields.Contains("@" + f.Name)) ||
                f.Check.Identifiers.Any(id => id is "whileprintingrecords" or "for" or "while" or "do") ||
                f.Check.Calls.Any(f.Scope.Layout.Functions.ContainsKey)) ||
            f.Check.References.Any(r => r.After && ReadPass(f.Scope)?.Columns.ContainsKey(r.Name) == true)).ToArray();
        if (active.Count == 0 && ordered.Length == 0) return null;

        var plan = new PrintVariables { reading = reading, drilldowns = drilldowns, rangeParameters = rangeParameters };
        int Register(Scope scope)
        {
            int index = plan.layouts.Count;
            plan.layouts.Add(scope.Layout);
            if (ReadPass(scope) is { } pass)
            {
                pass.ReplayAtPrint = true;
                plan.readingScopes.Add(index, (pass, plan.scripts.Count));
                plan.scripts.AddRange(pass.Scripts.Select(script => script with { Scope = index }));
            }
            return index;
        }
        if (reading?.ContainsKey(layout) == true) plan.mainScope = Register(new("Report", report, layout));
        var changed = new Dictionary<string, string>();
        try
        {
            var byName = candidates.Where(f => f.Condition == null).ToLookup(f => (f.Scope, f.Name.ToUpperInvariant()));
            var participants = new HashSet<Formula>();
            var pending = new Queue<Formula>(active.SelectMany(key => users[key]).Concat(ordered));
            while (pending.TryDequeue(out var formula))
            {
                if (!participants.Add(formula)) continue;
                foreach (var variable in Variables(formula))
                {
                    if (!active.Add(variable)) continue;
                    foreach (var related in users[variable]) pending.Enqueue(related);
                }
                foreach (string name in formula.Dependencies)
                {
                    var matches = byName[(formula.Scope, name.ToUpperInvariant())].ToArray();
                    if (matches.Length != 1) throw new NotSupportedException($"@{formula.Name}: EvaluateAfter needs a placed formula named @{name} in this report.");
                    pending.Enqueue(matches[0]);
                }
            }
            // A field whose called formulas cannot run leaves print preview together with the formulas that
            // share its variables, evaluation order or printed value. The rest of the report keeps its values.
            var blocked = participants.Where(f => f.CallError != null).ToList();
            foreach (var formula in blocked) warnings.Add("Print variables: " + formula.CallError);
            for (int i = 0; i < blocked.Count; i++)
                blocked.AddRange(participants.Where(other => !blocked.Contains(other) && Linked(blocked[i], other)).ToArray());
            participants.ExceptWith(blocked);
            if (participants.Count == 0) return null;
            var pageDependent = PageDependentLayoutRules(candidates, users);
            foreach (var group in candidates.Where(participants.Contains).GroupBy(f => f.Scope))
            {
                var scope = group.Key;
                var doc = XDocument.Parse(scope.Stem == "Report" ? main : children![scope.Stem], LoadOptions.PreserveWhitespace);
                int index = scope.Stem == "Report" && plan.mainScope >= 0 ? plan.mainScope : Register(scope);
                if (scope.Stem == "Report") plan.mainScope = index;
                plan.MarkCells(doc, group, index, formats?.Cells.GetValueOrDefault(scope.Stem) ?? [], pageDependent, warnings);
                plan.RemoveConvertedPrintClocks(doc, group);
                foreach (var field in group.Where(f => f.Condition == null || f.EmbeddedValue))
                    plan.evaluatedFields.Add((scope.Stem, field.Name.TrimStart('@').ToUpperInvariant()));
                changed.Add(scope.Stem, doc.ToString(SaveOptions.DisableFormatting));
            }
            plan.BindPrerequisites();
        }
        catch (NotSupportedException ex)
        {
            warnings.Add("Print variables: " + ex.Message);
            return null;
        }
        foreach (var (stem, text) in changed)
            if (stem == "Report") main = text; else children![stem] = text;
        return plan;

        void Collect(Scope scope)
        {
            var placed = scope.Definition.Sections.SelectMany(s => s.Objects).ToArray();
            var fields = placed.Select(ValueSource).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sites = (formats?.Cells.GetValueOrDefault(scope.Stem) ?? []).Concat(formats?.Images.GetValueOrDefault(scope.Layout) ?? []).ToArray();
            bool hasOrder = scope.Layout.Formulas.Values.Any(f => f.Text.Contains("evaluateafter", StringComparison.OrdinalIgnoreCase) ||
                f.Text.Contains("beforereadingrecords", StringComparison.OrdinalIgnoreCase)) ||
                sites.SelectMany(s => s.Rules).Any(rule => rule.Check.References.Any(r => r.After));
            // A reference to a named print formula evaluates it in the calling band. A read-time
            // column or a drilldown tab caption keeps its own pass.
            bool Callable(string name) => scope.Layout.Formulas.TryGetValue(name, out var f) && (!fields.Contains("@" + name) || ExplicitPrintFormula(f)) &&
                ReadPass(scope)?.Columns.ContainsKey("@" + name) != true &&
                (scope.Stem != "Report" || drilldowns?.TabFields.Any(t => t.Field.TrimStart('@').Equals(name, StringComparison.OrdinalIgnoreCase)) != true);
            // A field is also a candidate when it names a called formula that may use print state, directly or through
            // the formulas that one names. Bare {@HiddenUpdate} and {@Bridge} -> {@HiddenUpdate} both write in SP40.
            var callable = scope.Layout.Formulas.Where(f => Callable(f.Key)).ToArray();
            var stateful = callable.Where(f => MayUsePrintState(f.Value.Text)).Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            while (callable.FirstOrDefault(f => !stateful.Contains(f.Key) && NamesStateful(f.Value.Text)).Key is { } more) stateful.Add(more);
            bool NamesStateful(string text) => stateful.Any(name => text.Contains("{@" + name + "}", StringComparison.OrdinalIgnoreCase));
            bool Candidate(string text) => hasOrder || MayUsePrintState(text) || NamesStateful(text);
            var formulas = scope.Layout.Formulas.Where(f => fields.Contains("@" + f.Key.TrimStart('@')) && Candidate(f.Value.Text)).ToArray();
            var checks = FormulaEngine.CheckFormulas(formulas.Select(f => f.Value).ToArray(), functions: scope.Layout.Functions);
            var tabs = scope.Stem == "Report" && drilldowns != null ? drilldowns.TabFields.Where(t =>
                scope.Layout.Formulas.TryGetValue(t.Field.TrimStart('@'), out var source) && Candidate(source.Text)).ToArray() : [];
            var tabSources = tabs.Select(t => scope.Layout.Formulas[t.Field.TrimStart('@')]).ToArray();
            var tabChecks = FormulaEngine.CheckFormulas(tabSources, functions: scope.Layout.Functions);
            // The format formulas that print preview leaves to the report. Only one that names a formula can call one.
            var kept = new List<(string Name, ReportFormula Source)>();
            foreach (var obj in scope.Layout.Sections.SelectMany(section => section.Objects))
            {
                var rules = (obj.StoredFormatRules ?? []).Select(rule => (rule.Property, Source: rule.Expression));
                if (obj.StoredSuppression is { } suppression) rules = rules.Append(("Suppress", suppression));
                foreach (var (property, source) in rules)
                    if (source.Text.Contains("{@", StringComparison.Ordinal) && !kept.Exists(rule => rule.Name == obj.Name + "." + property) &&
                        !sites.Any(site => site.Rules.Any(rule => rule.Property == property && rule.Object.Name == obj.Name && rule.Object.Bounds == obj.Bounds)))
                        kept.Add((obj.Name + "." + property, source));
            }
            var keptChecks = FormulaEngine.CheckFormulas(kept.Select(rule => rule.Source).ToArray(), functions: scope.Layout.Functions);
            var called = CalledFormulas(scope, Callable, checks.Concat(tabChecks).Concat(sites.SelectMany(s => s.Rules).Select(r => r.Check)).Concat(keptChecks));
            for (int i = 0; i < kept.Count; i++)
                if (Calling(new(scope, kept[i].Name, kept[i].Source, keptChecks[i]), called) is { Callees: [var callee, ..] } caller)
                    keptCallers.Add(caller with { CallError = caller.CallError ??
                        $"@{caller.Name}: a format formula or drilldown caption cannot call @{callee} in print preview." });
            for (int i = 0; i < formulas.Length; i++) candidates.Add(Calling(new(scope, formulas[i].Key, formulas[i].Value, checks[i]), called));
            for (int i = 0; i < tabs.Length; i++)
                candidates.Add(Calling(new(scope, tabs[i].Field.TrimStart('@'), tabSources[i], tabChecks[i], Tab: tabs[i]), called));
            foreach (var site in sites)
                foreach (var rule in site.Rules)
                {
                    string owner = rule.TextElement is { } element ? FormattableString.Invariant($"{site.Name}[{element.Element.Index}]") : site.Name;
                    string name = rule.Property == PrintTextElements.PrintedValue ? rule.TextElement!.PrintedName! : owner + "." + rule.Property;
                    var candidate = Calling(new(scope, name, rule.Source, rule.Check, site, rule), called);
                    if (candidate.CallError == null && (FormatProperties.IsNumericFormatProperty(rule.Property) ||
                        rule.Property == "BooleanOutput" || FormatProperties.IsTemporalFormatProperty(rule.Property) ||
                        rule.Property == "DisplayString" && (rule.NumberField != null || rule.BooleanField != null || rule.TemporalField != null)))
                    {
                        string? unsupported = candidate.Check.Error
                            ?? (candidate.Check.References.Any(r => r.Summary != null) || candidate.Check.Identifiers.Contains("whilereadingrecords")
                                ? "this script needs a record or summary evaluation phase before printing."
                                : candidate.Check.Identifiers.Contains("beforereadingrecords")
                                    ? "BeforeReadingRecords needs a named formula field."
                                    : null);
                        if (unsupported != null) candidate = candidate with { CallError = $"@{name}: {unsupported}" };
                    }
                    candidates.Add(candidate);
                }
            foreach (var sub in placed.OfType<SubreportObject>())
            {
                var stem = RdlConverter.SubreportRdlName(scope.Stem + "_", sub.SubreportName);
                if (sub.OnDemand || sub.Report == null || children?.ContainsKey(stem) != true) continue;
                var child = scope.Layout.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] == sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture));
                if (child != null) Collect(new(stem, sub.Report, child.Layout));
            }
        }

        // Gather the named value dependencies of print scripts and the names those dependencies reference.
        Dictionary<string, Helper> CalledFormulas(Scope scope, Func<string, bool> callable, IEnumerable<FormulaEngine.Check> callers)
        {
            var helpers = new Dictionary<string, Helper>(StringComparer.OrdinalIgnoreCase);
            var names = callers.SelectMany(Plain).Where(callable).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            while (names.Length > 0)
            {
                var sources = names.Select(name => scope.Layout.Formulas[name]).ToArray();
                var checks = FormulaEngine.CheckFormulas(sources, functions: scope.Layout.Functions);
                for (int i = 0; i < names.Length; i++)
                    helpers.Add(names[i], new(names[i], sources[i], checks[i], Plain(checks[i]).Where(callable).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
                names = helpers.Values.SelectMany(h => h.Callees).Where(name => !helpers.ContainsKey(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            return helpers;
        }

        // The caller takes the variables, identifiers, functions and inputs of every formula it calls, so it joins
        // their print order and binds their database fields. The calls themselves become earlier print events.
        Formula Calling(Formula caller, Dictionary<string, Helper> called)
        {
            var own = caller.Check;
            var callees = Plain(own).Where(called.ContainsKey).ToArray();
            if (callees.Length == 0) return caller;
            var closure = new List<Helper>();
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? error = caller.Condition is { Property: not ("Suppress" or PrintTextElements.PrintedValue) } || caller.Tab != null ? $"a format formula or drilldown caption cannot call @{callees[0]} in print preview." :
                BeforeRecords(caller) ? $"a BeforeReadingRecords formula cannot call @{callees[0]} in print preview." : null;
            // Visit every callee, also after a failure. A caller that print preview cannot run still takes all the
            // variables it would change, so the formulas that share them leave print preview with it.
            foreach (string name in callees)
            {
                string? visitError = Visit(called[name]);
                error ??= visitError;
            }
            bool IsCall(FormulaEngine.Reference r) => r.Name.StartsWith('@') && !r.After && r.Summary == null &&
                closure.Any(helper => helper.Name.Equals(r.Name[1..], StringComparison.OrdinalIgnoreCase));
            return caller with
            {
                Check = own with
                {
                    // A called formula's EvaluateAfter is reported below. It does not order the caller.
                    References = own.References.Concat(closure.SelectMany(h => h.Check.References.Where(r => !r.After))).Where(r => !IsCall(r)).ToArray(),
                    Identifiers = own.Identifiers.Union(closure.SelectMany(h => h.Check.Identifiers)).ToArray(),
                    Calls = own.Calls.Union(closure.SelectMany(h => h.Check.Calls)).ToArray(),
                    Variables = own.Variables.Concat(closure.SelectMany(h => h.Check.Variables)).Distinct().ToArray()
                },
                Helpers = closure.ToArray(),
                Callees = callees,
                OwnCheck = own,
                CallError = error == null ? null : $"@{caller.Name}: {error}"
            };

            // Callees first, then in the order the text names them.
            string? Visit(Helper helper)
            {
                if (closure.Contains(helper)) return null;
                if (!visiting.Add(helper.Name)) return $"@{helper.Name} refers to itself through another formula.";
                string? failure = Unsupported(helper);
                foreach (string name in helper.Callees)
                {
                    string? inner = Visit(called[name]);
                    failure ??= inner;
                }
                visiting.Remove(helper.Name);
                closure.Add(helper);
                return failure;
            }

            string? Unsupported(Helper helper)
            {
                var check = helper.Check;
                if (UnsupportedCall(check) is { } reason) return $"@{helper.Name}: {reason}";
                if (Plain(check).FirstOrDefault(name => !called.ContainsKey(name) && ReadPass(caller.Scope)?.Columns.ContainsKey("@" + name) != true) is { } other)
                    return $"@{helper.Name} refers to @{other}, which the report prints or reads separately. A placed formula must use WhilePrintingRecords to run at the caller's print position.";
                return null;
            }
        }
    }

    private static bool UsesPrintClock(FormulaEngine.Check check, ReportFormula source, ReportLayout layout) =>
        check.Identifiers.Contains("whileprintingrecords") && PrintScripts.UsesReportClock(source, layout);

    // The converter compiles all calculated columns, including those whose text the print
    // interpreter supplies. Its fallback for a saved clock reads today's date or emits an
    // invalid RDL expression. A WhilePrintingRecords value cannot be read by record selection.
    private void RemoveConvertedPrintClocks(XDocument doc, IEnumerable<Formula> formulas)
    {
        var names = formulas.Where(f => (f.Condition == null || f.EmbeddedValue) && f.Tab == null)
            .SelectMany(f => f.Helpers.Select(h => (h.Name, h.Source, h.Check, f.Scope.Layout)).Append((f.Name, f.Source, f.Check, f.Scope.Layout)))
            .Where(f => UsesPrintClock(f.Check, f.Source, f.Layout))
            .Select(f => FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = "{@" + f.Name + "}" }))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0) return;
        XNamespace ns = doc.Root!.Name.Namespace;
        var fields = doc.Descendants(ns + "Field").Where(f => names.Contains("=Fields!" + (string?)f.Attribute("Name") + ".Value"));
        var inline = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in fields.Select(f => f.Element(ns + "Value")).OfType<XElement>())
        {
            if (column.Value.StartsWith('=')) inline.Add("=(" + column.Value[1..] + ")");
            column.Value = "=Nothing";
        }
        foreach (var cell in doc.Descendants(ns + "Textbox").Where(c => c.Element(ns + "ToolTip")?.Value.Contains(prefix, StringComparison.Ordinal) == true))
            if (cell.Element(ns + "Value") is { } value && inline.Contains(value.Value)) value.Value = "=Nothing";
    }

    private static bool Pure(Formula formula) => !formula.Check.Variables.Any(v => v.Assigned) &&
        !formula.Check.Calls.Any(formula.Scope.Layout.Functions.ContainsKey) && !BeforeRecords(formula);

    // Two formulas that share a variable, an evaluation order or a printed value give one print result together.
    private static bool Linked(Formula a, Formula b) => Variables(a).Intersect(Variables(b)).Any() ||
        a.Scope == b.Scope && (Uses(a, b) || Uses(b, a) || SameNumberFormat(a, b) || SameTemporalFormat(a, b));

    private static bool SameNumberFormat(Formula a, Formula b) =>
        a.Cell != null && ReferenceEquals(a.Cell, b.Cell) &&
        a.Condition != null && FormatProperties.IsNumericFormatProperty(a.Condition.Property) &&
        b.Condition != null && FormatProperties.IsNumericFormatProperty(b.Condition.Property);

    private static bool SameTemporalFormat(Formula a, Formula b) =>
        a.Cell != null && ReferenceEquals(a.Cell, b.Cell) &&
        a.Condition != null && FormatProperties.IsTemporalFormatProperty(a.Condition.Property) &&
        b.Condition != null && FormatProperties.IsTemporalFormatProperty(b.Condition.Property);

    private static bool Uses(Formula user, Formula target) => (target.Condition == null || target.EmbeddedValue) && target.Tab == null &&
        (user.Dependencies.Contains(target.Name, StringComparer.OrdinalIgnoreCase) ||
         string.Equals(user.Condition?.Field, "@" + target.Name, StringComparison.OrdinalIgnoreCase));

    // The script itself changes no variable. Its print effects come from the formulas it calls.
    private static bool WritesThroughCalls(Formula formula) => formula.Helpers.Length > 0 && !formula.Own.Variables.Any(v => v.Assigned) &&
        !formula.Own.Calls.Any(formula.Scope.Layout.Functions.ContainsKey) && !BeforeRecords(formula);

    private static bool Sizing(Formula formula) => formula.Condition is { TextElement: null, Property: "CanGrow" or "KeepTogether" or "FontSize" };

    // SAP reevaluates a page-sensitive sizing rule even partway through a field. Our print
    // events run once per logical placement. Keep its saved size until split-page evaluation is supported.
    private static HashSet<Formula> PageDependentLayoutRules(List<Formula> candidates, ILookup<VariableKey, Formula> variableUsers)
    {
        if (!candidates.Any(Sizing)) return [];
        var namedInputs = candidates.SelectMany(f =>
        {
            var names = f.Check.References.Select(r => r.Name);
            if (f.Condition is { UsesPrintedField: true, Field: { } current }) names = names.Append(current);
            return names.Where(n => n.StartsWith('@')).Select(n => (Key: (f.Scope, n[1..].ToUpperInvariant()), Consumer: f));
        }).ToLookup(p => p.Key, p => p.Consumer);
        var pageFields = candidates.Select(f => f.Scope).Distinct().ToDictionary(s => s, s => s.Definition.Sections
            .Where(section => section.Type is SectionType.PageHeader or SectionType.PageFooter)
            .SelectMany(section => section.Objects).Select(ValueSource).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase));
        bool InPageBand(Formula f) => f.Condition is { } rule
            ? f.Scope.Definition.Sections.ElementAtOrDefault(rule.Section)?.Type is SectionType.PageHeader or SectionType.PageFooter
            : pageFields[f.Scope].Contains("@" + f.Name);

        var pending = new Queue<Formula>(candidates.Where(f => UsesPage(f.Check) || !BeforeRecords(f) && InPageBand(f)));
        var seen = new HashSet<Formula>();
        var tracedVariables = new HashSet<VariableKey>();
        while (pending.TryDequeue(out var source))
        {
            if (!seen.Add(source)) continue;
            foreach (var variable in Variables(source, assignedOnly: true).Where(tracedVariables.Add))
                foreach (var reader in variableUsers[variable]) pending.Enqueue(reader);
            if (source.Condition == null)
                foreach (var reader in namedInputs[(source.Scope, source.Name.ToUpperInvariant())]) pending.Enqueue(reader);
        }
        seen.RemoveWhere(f => !Sizing(f));
        return seen;
    }

    private void MarkCells(XDocument doc, IEnumerable<Formula> formulas, int scope,
        IReadOnlyList<PrintConditionalFormats.ConditionalCell> sites, HashSet<Formula> pageDependent, List<string> warnings)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        var cells = doc.Descendants(ns + "Textbox").Where(b =>
            ((string?)b.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) != true).ToArray();
        var fields = doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet").FirstOrDefault(e => (string?)e.Attribute("Name") == "DataSet1")?
            .Element(ns + "Fields")?.Elements(ns + "Field").ToArray() ?? [];
        var targets = new Dictionary<XElement, List<Formula>>();
        var repeatedCells = sites.Where(site => site.FormulaField != null)
            .ToDictionary(site => site.Name, site => site.FormulaField!, StringComparer.Ordinal);
        var repeatedNames = repeatedCells.Values.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var embedded = formulas.Where(f => f.EmbeddedValue).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string name in embedded) embeddedNames.Add((scope, name.ToUpperInvariant()));
        var calledNames = formulas.SelectMany(f => f.Helpers).Select(h => h.Name).Concat(embedded).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var definition = formulas.First().Scope.Definition;
        var calledBands = definition.Sections.Select((band, index) => (band, index))
            .Where(s => s.band.Type is (SectionType.Details or SectionType.PageHeader or SectionType.GroupHeader or SectionType.GroupFooter) && s.band.Objects.OfType<FieldObject>()
                .Any(field => field.FieldName.StartsWith('@') && calledNames.Contains(field.FieldName[1..])))
            .Select(s => s.index).ToHashSet();
        var sizingReaders = formulas.Where(f => Sizing(f) && !pageDependent.Contains(f) &&
            f.Scope.Definition.Sections.ElementAtOrDefault(f.Condition!.Section)?.Type == SectionType.Details &&
            f.Check.Variables.Count > 0 && !f.Check.Variables.Any(v => v.Assigned) &&
            f.Dependencies.Length == 0 && !f.Check.Calls.Any(f.Scope.Layout.Functions.ContainsKey)).ToHashSet();
        bool orderedScope = sizingReaders.Count > 0 || formulas.Any(f => f.Dependencies.Length > 0 || f.Condition == null && repeatedNames.Contains(f.Name));
        var early = formulas.Where(BeforeRecords).ToArray();
        var earlyParameters = early.SelectMany(f => f.Check.References).Where(r => r.Name.StartsWith('?'))
            .Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var formula in formulas)
        {
            string name = formula.Name;
            bool independent = formula.Condition == null && formula.Tab == null && (UsesRecord(formula.Check) || NeedsBoundSelection(formula) || formula.Check.Identifiers.Contains("whileprintingrecords")) &&
                formula.Check.Variables.Count == 0 && formula.Dependencies.Length == 0;
            bool repeated = formula.Condition == null && formula.Tab == null && repeatedNames.Contains(name);
            var matches = formula.Tab is { } tab ? cells.Where(b => (string?)b.Attribute("Name") == tab.Cell) : formula.Cell != null
                ? doc.Descendants(ns + formula.Cell.Element).Where(b => (string?)b.Attribute("Name") == formula.Cell.Name)
                : ValueCells();
            var positions = matches.ToArray();
            if (positions is [var growing] && ApplyGrowingFormat(formula, growing)) continue;
            if (positions.Length == 0 || !independent && !repeated && positions.Length != 1 ||
                positions.Any(cell => cell.Element(ns + "ToolTip") != null || !independent && formula.Condition?.TextElement == null && formula.Condition?.Property != "SuppressDuplicate" && formula.Condition?.NumberField == null && formula.Condition?.BooleanField == null && formula.Condition?.TemporalField == null &&
                    !(formula.Condition?.Property == "Suppress" && formula.Cell?.Rules.Any(r => FormatProperties.IsNumericFormatProperty(r.Property)) == true) &&
                    cell.Element(ns + "CanGrow")?.Value == "true" && !PrintObjectFlow.Measures(cell)))
                throw new NotSupportedException($"@{name}: print preview needs one fixed-size field or text object at this placement.");
            foreach (var cell in positions)
            {
                if (!targets.TryGetValue(cell, out var list)) targets.Add(cell, list = []);
                list.Add(formula);
            }

            IEnumerable<XElement> ValueCells()
            {
                string source = "@" + name.TrimStart('@');
                var placements = formula.Scope.Definition.Sections.SelectMany(s => s.Objects)
                    .Where(o => source.Equals(ValueSource(o), StringComparison.OrdinalIgnoreCase)).ToArray();
                if (repeated)
                    return cells.Where(box => (string?)box.Attribute("Name") is { } key && repeatedCells.TryGetValue(key, out var field) &&
                        field.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (!independent && placements.Length != 1)
                    throw new NotSupportedException($"@{name}: cannot identify its separate print placements in this report.");
                var value = FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = "{" + source + "}" });
                // In page bands the converter can inline the calculated dataset field into the textbox.
                // Match both the placed object's name and its calculated expression.
                var computed = fields.FirstOrDefault(f => value.Equals("=Fields!" + (string?)f.Attribute("Name") + ".Value",
                    StringComparison.OrdinalIgnoreCase))?.Element(ns + "Value")?.Value;
                var inlined = computed?.StartsWith('=') == true ? "=(" + computed[1..] + ")" : null;
                var names = placements.Where(o => o.Name.Length > 0).Select(o => RdlConverter.SubreportRdlName("", o.Name)).ToHashSet();
                return cells.Where(b => string.Equals(b.Element(ns + "Value")?.Value, value, StringComparison.OrdinalIgnoreCase) ||
                    inlined != null && names.Contains((string?)b.Attribute("Name") ?? "") && b.Element(ns + "Value")?.Value == inlined ||
                    sites.Any(site => site.Name == (string?)b.Attribute("Name") && string.Equals(site.OriginalValue, value, StringComparison.OrdinalIgnoreCase)));
            }
        }

        int PlacedSection(Formula formula) => formula.Condition?.Section ?? formula.Tab?.Section ??
            formula.Scope.Definition.Sections.FindIndex(section => section.Objects.Any(obj =>
                string.Equals(ValueSource(obj), "@" + formula.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase)));

        var detailTable = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        var detailRows = detailTable?.Element(ns + "Details");
        var tableHeader = detailTable?.Element(ns + "Header");
        var groupHeaders = detailTable?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup")
            .Select(g => g.Element(ns + "Header")) ?? [];
        var sectionRows = groupHeaders.Append(detailRows)
            .SelectMany(section => section?.Element(ns + "TableRows")?.Elements(ns + "TableRow") ?? []).ToArray();
        // Every row of the table in print order: the group headers and Details rows above, then the group footers,
        // innermost first. A row's place in this list is its SectionMark order; the first sectionRows.Length are sectionRows.
        var groupFooters = detailTable?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").Reverse()
            .Select(g => g.Element(ns + "Footer")) ?? [];
        var tableRows = sectionRows.Concat(groupFooters.SelectMany(section => section?.Element(ns + "TableRows")?.Elements(ns + "TableRow") ?? []))
            .ToArray();
        int firstPlacement = placements.Count;
        bool InTableHeader(XElement cell) => tableHeader != null && cell.Ancestors(ns + "Header").Contains(tableHeader);

        var headerReaders = new HashSet<XElement>();
        // SAP shows the page header after its first group header or Details section, including an empty group header.
        if (detailRows != null && tableHeader != null && formulas.FirstOrDefault()?.Scope is { Stem: "Report" } main &&
            !main.Definition.Sections.Where(s => s.Type == SectionType.PageHeader).SelectMany(s => s.Objects).OfType<SubreportObject>().Any())
        {
            // The converter can place the Crystal page header in the data table's repeating header.
            var headerCells = targets.Where(t => InTableHeader(t.Key) || t.Key.Ancestors(ns + "PageHeader").Any()).ToArray();
            // A field or its Suppress condition that writes through a called formula runs in this pass with
            // the pure readers. A field that changes a variable directly keeps the header in place.
            if (headerCells.All(t => t.Value.All(Pure) || WaitsForFirstRecord(t.Value) && t.Value.All(f => Pure(f) || WritesThroughCalls(f))))
                foreach (var (cell, sources) in headerCells)
                    if (InTableHeader(cell) && WaitsForFirstRecord(sources)) headerReaders.Add(cell);
        }

        bool WaitsForFirstRecord(List<Formula> sources) => sources.Any(f => f.Check.Variables.Count > 0) &&
            sources.All(f => f.Tab == null && (f.Condition == null || f.Condition.Property == "Suppress" && WritesThroughCalls(f)) &&
                f.Check.Error == null && f.Dependencies.Length == 0 && !UsesRecord(f.Check) && !NeedsBoundSelection(f) &&
                !f.Check.References.Any(r => r.Summary != null || r.Name.StartsWith('@') && reading?.GetValueOrDefault(f.Scope.Layout)?.Columns.ContainsKey(r.Name) != true));

        if (headerReaders.Count > 0 && detailRows != null)
            foreach (var box in detailRows.Descendants(ns + "Textbox"))
                if (box.Element(ns + "CanGrow")?.Value == "true" && box.Attribute(PrintObjectFlow.KeepWhen) == null &&
                    box.Attribute(PrintObjectFlow.NeighborKeep) is { } keep)
                    box.SetAttributeValue(PrintObjectFlow.KeepWhen, keep.Value);
        foreach (var (cell, sources) in targets)
        {
            var bindings = new Dictionary<string, Input>(StringComparer.OrdinalIgnoreCase);
            foreach (string parameter in earlyParameters)
                bindings.Add(parameter, BindInput(sources[0].Scope, fields, ns, doc, parameter));
            var ordered = sources.OrderBy(f => f.Tab != null).ThenBy(f => f.Condition != null && !f.EmbeddedValue).ToArray();
            var ids = new List<int>();
            foreach (var formula in ordered)
            {
                if (formula.Check.Error != null) throw new NotSupportedException($"@{formula.Name}: {formula.Check.Error}");
                if (formula.Check.References.Any(r => r.Summary != null) || formula.Check.Identifiers.Contains("whilereadingrecords"))
                    throw new NotSupportedException($"@{formula.Name}: this script needs a record or summary evaluation phase before printing.");
                if (formula.Condition != null && formula.Check.Identifiers.Contains("beforereadingrecords"))
                    throw new NotSupportedException($"@{formula.Name}: BeforeReadingRecords needs a named formula field.");
                bool before = BeforeRecords(formula);
                if (before && (formula.Check.Groups.Count != 0 || formula.Check.References.Any(r => !r.Name.StartsWith('?') && !r.Name.StartsWith('@')) ||
                    formula.Check.Identifiers.Any(id => id is "currentfieldvalue" or "recordnumber" or "groupnumber" or "onfirstrecord" or "onlastrecord" or "pagenumber" or "totalpagecount" or "pagenofm" or "whileprintingrecords")))
                    throw new NotSupportedException($"@{formula.Name}: BeforeReadingRecords needs a value available before the first record.");
                string? current = formula.Check.Identifiers.Contains("currentfieldvalue", StringComparer.OrdinalIgnoreCase) ? formula.Condition?.Field : null;
                if (formula.Condition?.NumberField is { } numberField)
                {
                    if (FormatProperties.IsNumericFormatProperty(formula.Condition.Property))
                        numberFormats.Add(scripts.Count, numberField);
                    if (ordered[0].Condition != null && formula.Cell?.OriginalValue is { Length: > 1 } expression && expression[0] == '=')
                    {
                        // This is the value at this physical placement. A grouped summary can differ from its detail field.
                        bindings.TryAdd(PlacedNumber, new(PlacedNumber, expression[1..], "Decimal"));
                        if (current != null) current = PlacedNumber;
                    }
                }
                if (formula.Condition?.BooleanField is { } booleanField)
                {
                    if (formula.Condition.Property == "BooleanOutput")
                        booleanFormats.Add(scripts.Count, booleanField);
                    if (ordered[0].Condition != null && formula.Cell?.OriginalValue is { Length: > 1 } expression && expression[0] == '=')
                    {
                        bindings.TryAdd(PlacedBoolean, new(PlacedBoolean, expression[1..], "Boolean"));
                        if (current != null) current = PlacedBoolean;
                    }
                }
                if (formula.Condition?.TemporalField is { } temporalField)
                {
                    if (FormatProperties.IsTemporalFormatProperty(formula.Condition.Property))
                        temporalFormats.Add(scripts.Count, temporalField);
                    if (ordered[0].Condition != null && formula.Cell?.OriginalValue is { Length: > 1 } expression && expression[0] == '=')
                    {
                        bindings.TryAdd(PlacedTemporal, new(PlacedTemporal, expression[1..], "DateTime"));
                        if (current != null) current = PlacedTemporal;
                    }
                }
                if (formula.Check.Identifiers.Contains("groupnumber") && !bindings.ContainsKey(PrintGroupNumbers.Input))
                    bindings.Add(PrintGroupNumbers.Input, new(PrintGroupNumbers.Input, PrintGroupNumbers.At(cell), "Int32", "1:0"));
                foreach (var group in formula.Check.Groups)
                {
                    if (bindings.ContainsKey(group.Input)) continue;
                    var table = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1")
                        ?? throw new NotSupportedException($"GroupName needs a report grouped on {{{group.Name}}}.");
                    bindings.Add(group.Input, new(group.Input, PrintGroupNames.Expression(group, formula.Scope.Definition.Groups, table), "String", "0:"));
                }
                var groupFields = formula.Check.Groups.ToLookup(g => g.Name, StringComparer.OrdinalIgnoreCase);
                var adjacent = formula.Check.Adjacent.ToLookup(a => a.Name, StringComparer.OrdinalIgnoreCase);
                var names = formula.Check.References.Where(r => !r.After).GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > adjacent[g.Key].Count() + groupFields[g.Key].Count()).Select(g => g.Key);
                foreach (var neighbor in formula.Check.Adjacent.Distinct())
                {
                    string key = "\u0001" + neighbor.Operation + ":" + neighbor.Name;
                    if (bindings.ContainsKey(key)) continue;
                    bindings.Add(key, AdjacentInput(formula.Scope, cell, neighbor));
                }
                var afterNames = formula.Dependencies.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var earlier = names.Where(n => n.StartsWith('@') && afterNames.Contains(n[1..])).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                names = names.Except(earlier, StringComparer.OrdinalIgnoreCase);
                if (current != null && ordered[0].Condition != null && formula.Condition?.TextElement?.PrintedName == null) names = names.Append(current);
                foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
                    if (!bindings.ContainsKey(name)) bindings.Add(name, BindInput(formula.Scope, fields, ns, doc, name));
                if (pageDependent.Contains(formula) && PrintObjectFlow.Measures(cell))
                {
                    savedLayoutDefaults.Add(scripts.Count);
                    var rule = formula.Condition!;
                    string label = FormatProperties.Specs.First(spec => spec.Key == rule.Property).Label;
                    string warning = $"{rule.Object.Name}: print preview uses the saved {label} setting for this page-dependent formula.";
                    if (!warnings.Contains(warning)) warnings.Add(warning);
                }
                if (formula.Tab != null) tabScripts.Add(scripts.Count);
                if (formula.Condition?.Static == true) staticScripts.Add(scripts.Count);
                else if (formula.Condition is { Property: "OneCurrencySymbolPerPage" } oneSymbol) oneSymbolScripts.Add(scripts.Count, oneSymbol.Object.Name);
                if (formula.Condition?.TextElement is { } element) textElements.Add(scripts.Count, element);
                if (formula.Condition is { Property: "Hyperlink", Link: { } link }) hyperlinkScripts.Add(scripts.Count, link);
                if (formula.Condition is { Property: "DropShadow" or "DeltaX" or "DeltaWidth", DropShadowDefault: true }) dropShadowDefaults.Add(scripts.Count, true);
                ids.Add(scripts.Count);
                scripts.Add(new(formula.Name, formula.Source, scope, formula.EmbeddedValue ? null : formula.Condition?.Property, current, earlier.Length == 0 ? null : earlier, before,
                    NeedsPage: formula.Scope.Stem == "Report" && UsesPage(formula.Check), NeedsRecord: UsesRecord(formula.Check)));
            }
            var first = ordered[0];
            // One script per called formula and report scope. Each print position gives it its own event.
            HelperScript CallScript(Helper helper)
            {
                if (!helperScripts.TryGetValue((scope, helper.Name.ToUpperInvariant()), out int script))
                {
                    helperScripts.Add((scope, helper.Name.ToUpperInvariant()), script = scripts.Count);
                    scripts.Add(new(helper.Name, helper.Source, scope, NeedsPage: first.Scope.Stem == "Report" && UsesPage(helper.Check),
                        NeedsRecord: UsesRecord(helper.Check)));
                }
                bool canRedisplay = helper.Callees.Length > 0 && !helper.Check.Variables.Any(v => v.Assigned) &&
                    !helper.Check.Calls.Any(first.Scope.Layout.Functions.ContainsKey);
                return new(script, helper.Callees, canRedisplay);
            }
            var calls = ordered.Select((f, i) => (f, script: ids[i])).Where(x => x.f.Helpers.Length > 0)
                .ToDictionary(x => x.script, x => new Calls(x.f.Helpers.Select(CallScript).ToArray(), x.f.Callees));
            var duplicate = ordered.Select(f => f.Condition).FirstOrDefault(rule => rule?.Property == "SuppressDuplicate");
            if (duplicate?.Field is string field)
            {
                if (first.Condition != null && !bindings.ContainsKey(field))
                    bindings.Add(field, BindInput(first.Scope, fields, ns, doc, field, allowCalculated: true));
                if (first.Scope.Definition.Groups.Count > 0 && !bindings.ContainsKey(PrintGroupNumbers.Input))
                    bindings.Add(PrintGroupNumbers.Input, new(PrintGroupNumbers.Input, PrintGroupNumbers.At(cell), "Int32"));
            }
            var cellSite = ordered.Select(f => f.Cell).FirstOrDefault(c => c != null);
            if (cellSite?.SuppressedExpression is string suppressedExpr)
                bindings.TryAdd(SuppressedCell, new(SuppressedCell, suppressedExpr, "Boolean", "5:False"));
            var inputs = bindings.Values.ToArray();
            int id = placements.Count;
            // A called formula runs once in each section and record of each linked instance. Without the instance,
            // a later instance's record finds the call of the first instance's record with the same number.
            bool calledField = ordered.Any(f => f.EmbeddedValue) || first.Condition == null && first.Tab == null && calledNames.Contains(first.Name);
            // One symbol per page starts again in each subreport instance (SAP SP40), so the field reads its instance.
            bool oneSymbolPerPage = ordered.Any(f => f.Condition is { NumberField: { } number } rule &&
                (rule.Property == "OneCurrencySymbolPerPage" || number.NumberDisplay?.OneSymbolPerPage == true));
            bool childInstance = first.Scope.Stem != "Report" && (oneSymbolPerPage || duplicate != null || readingScopes.ContainsKey(scope) || orderedScope || early.Length > 0 ||
                calls.Count > 0 || calledField || ordered.Any(f => f.Check.Variables.Any(v => v.Scope == 1)));
            bool repeatedValue = repeatedCells.TryGetValue((string?)cell.Attribute("Name") ?? "", out var repeatedField) &&
                first.Condition == null && first.Tab == null && repeatedField.Name.Equals(first.Name, StringComparison.OrdinalIgnoreCase);
            int band = repeatedValue ? repeatedField!.Section : PlacedSection(first);
            int section = repeatedValue || orderedScope ? band : -1;
            int sectionRow = headerReaders.Count == 0 ? -1 : Array.FindIndex(sectionRows, bandRow => cell.Ancestors(ns + "TableRow").Contains(bandRow));
            var after = ordered.SelectMany(f => f.Dependencies.Where(name => f.Condition == null || first.Condition != null ||
                !name.Equals(first.Name, StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            bool needsRecord = ids.Any(i => scripts[i].NeedsRecord);
            // A placed field can move left of or above another field without changing the order in which
            // SAP evaluates a called formula. The native placement survives font metrics and page rendering.
            int nativeOrder = calledBands.Contains(band)
                ? repeatedField?.Order ?? definition.Sections[band].Objects.FindIndex(o => first.Condition is { } rule
                    ? ReferenceEquals(rule.Object, o) : string.Equals(ValueSource(o), "@" + first.Name, StringComparison.OrdinalIgnoreCase))
                : -1;
            // A record that a Suppress formula of its Details section hides prints no field, yet uses up the page's
            // symbol (SAP SP40). The field then reads its record number and the page break after it, to find those records.
            bool hiddenRecords = oneSymbolPerPage && definition.Sections.ElementAtOrDefault(band) is { Type: SectionType.Details } bandSection &&
                (bandSection.SuppressFormula != null || first.Scope.Layout.Sections.Any(s => s.FileIndex == band &&
                    s.StoredFormatRules?.Any(r => r.Property == "SectionSuppress") == true));
            string? breakAfter = hiddenRecords ? BreakAfterRecord(cell, ns) : null;
            var mainBand = scope == mainScope ? definition.Sections.ElementAtOrDefault(band)?.Type : null;
            bool hasRowNumber = orderedScope || needsRecord || sectionRow >= 0 || headerReaders.Contains(cell) || calls.Count > 0 || calledField || nativeOrder >= 0 ||
                hiddenRecords;
            placements.Add(new(ids.ToArray(), inputs, childInstance, orderedScope, needsRecord, section, after)
            {
                Band = band,
                HiddenRecords = hiddenRecords,
                MainDetail = mainBand == SectionType.Details,
                SymbolBeforeDetailsOnly = oneSymbolPerPage && mainBand is SectionType.GroupHeader or SectionType.GroupFooter or SectionType.ReportFooter,
                SectionOrder = hiddenRecords ? Array.FindIndex(tableRows, tableRow => cell.Ancestors(ns + "TableRow").Contains(tableRow)) : -1,
                NativeOrder = nativeOrder,
                CallsByScript = calls,
                // Only a detail record shows the header's later run. A report-header field also reads row 1, before it.
                LateDisplay = sectionRow >= 0 && definition.Sections.ElementAtOrDefault(band)?.Type == SectionType.Details &&
                    first.Helpers.Length > 0 && !headerReaders.Contains(cell) &&
                    ordered.All(f => f.Helpers.Length > 0 ? WritesThroughCalls(f) : Pure(f)),
                AfterDetailValues = ordered.All(sizingReaders.Contains),
                DuplicateRule = duplicate,
                RepeatedValue = repeatedValue,
                Suppressed = cellSite?.Suppressed == true || repeatedField?.Suppressed == true,
                HeaderReader = headerReaders.Contains(cell),
                SectionRow = sectionRow,
                HasRowNumber = hasRowNumber,
                // A header field that writes through a called formula moves with the readers (see PassedByHeader).
                PassesHeader = ordered.All(Pure) || first.Scope.Definition.Sections.ElementAtOrDefault(band)?.Type == SectionType.ReportHeader
            });
            // The empty pass prints once. A formula that requires a database field has no data to display.
            // A blank-suppressed subreport has no copy of its embedded placements. Only
            // a rewritten text object can show (and therefore evaluate) its empty-pass values.
            var embeddedValue = ordered.FirstOrDefault(f => f.EmbeddedValue)?.Condition?.TextElement;
            bool emptySection = embeddedValue != null || (needsRecord || sectionRow >= 0 || headerReaders.Contains(cell)) &&
                inputs.All(input => input.Name.StartsWith('?') || input.EmptyRecord != null);
            cell.Add(new XElement(ns + "ToolTip", Tag(false)));
            // On overflow the table may evaluate the page footer with the row
            // that moved to the next page. For a simple numeric footer, carry
            // its input on an existing detail cell with the same expression.
            if (first.Scope.Stem == "Report" && definition.Groups.Count == 0 && definition.DetailColumns == null &&
                definition.Sections.ElementAtOrDefault(band)?.Type == SectionType.PageFooter &&
                inputs is [{ Name: PlacedNumber }] && !hasRowNumber && ordered.All(f => f.Condition?.Static == true) &&
                sectionRows is [var detailRow] && detailRow.Element(ns + "Visibility") == null &&
                cellSite?.OriginalValue is { } source && source.StartsWith("=Fields!", StringComparison.Ordinal) &&
                detailRow.Descendants(ns + "Textbox").FirstOrDefault(t => t.Element(ns + "Value")?.Value == source &&
                    t.Element(ns + "Visibility") == null && t.Element(ns + "ToolTip") == null &&
                    t.Element(ns + "CanGrow")?.Value != "true" && !targets.ContainsKey(t)) is { } carrier)
                carrier.Add(new XElement(ns + "ToolTip", Tag(false, lastDetail: true)));
            if ((BeforeRecords(first) || emptySection) && (string?)cell.Attribute("Name") is string cellName &&
                doc.Descendants(ns + "Textbox").FirstOrDefault(b => (string?)b.Attribute("Name") == cellName + "_NoRows") is { } emptyCell &&
                (embeddedValue == null || embeddedValue.MarksEmptyCopy(emptyCell)))
                emptyCell.Add(new XElement(ns + "ToolTip", Tag(true)));

            string Tag(bool empty, bool lastDetail = false)
            {
                string marker = lastDetail ? prefix + "last|" : prefix;
                string expression = $"=\"{marker}{id.ToString(CultureInfo.InvariantCulture)}|\"";
                if (childInstance)
                {
                    string sentinel = RdlConverter.RowSentinelDataSetName;
                    expression += $" & CStr(First(Fields!{sentinel}.Value, \"{sentinel}\")) & \"|\"";
                }
                if (hasRowNumber)
                {
                    // A standalone RDL page band has no current dataset row. Its pure print
                    // events run in page order and need no row number for ordering detail values.
                    bool pageOnly = !needsRecord && cell.Ancestors().Any(e => e.Name == ns + "PageHeader" || e.Name == ns + "PageFooter");
                    string row = pageOnly ? "0" : "RowNumber(Nothing)";
                    if (empty) row = "1";
                    else if (headerReaders.Contains(cell)) row = $"IIf(CountRows(\"DataSet1\") = 0, 1, {row})";
                    expression += $" & CStr({row}) & \"|\"";
                }
                if (hiddenRecords) expression += empty || breakAfter == null ? " & \"0|\"" : $" & IIf({breakAfter}, \"1|\", \"0|\")";
                if (needsRecord) expression += empty ? " & \"0|\"" : " & CStr(CountRows(\"DataSet1\")) & \"|\"";
                foreach (var input in inputs)
                {
                    if (input.Constant != null) continue;
                    if (empty && (input.EmptyRecord != null || embeddedValue != null && !input.Name.StartsWith('?')))
                    {
                        expression += $" & \"{input.EmptyRecord ?? "-1:"}\"";
                        continue;
                    }
                    string expr = input.Expression;
                    string value = input.Type == "DateTime" ? $"Format({expr}, \"yyyy-MM-ddTHH:mm:ss\")" : $"CStr({expr})";
                    expression += $" & IIf(IsNothing({expr}), \"-1:\", CStr(Len({value})) & \":\" & {value})";
                }
                return expression;
            }
        }
        // A section with no printed formula still sets the page header's evaluation boundary, and a record hidden by its
        // Details section's Suppress formula uses up the page's currency symbol on the page of the last section printed
        // before it (see CountHiddenRecords). Any item of the section that prints shows it: a field hidden on this record
        // leaves the others, and the band rectangle shows a section whose fields are all hidden. Tag only items without a
        // tooltip. No item is added or resized. The page header needs the group header and Details rows of the main report;
        // hidden records need every row of their report's table, group footers too, in each subreport instance.
        bool headerSections = headerReaders.Count > 0 && sectionRows.Length > 1;
        bool hiddenSections = placements.Skip(firstPlacement).Any(p => p.HiddenRecords);
        if (headerSections) (headerScope, headerBands) = (scope, sectionRows.Length);
        // A main group or report footer, or a later group header, loses the
        // symbol after the first Details row on the physical page (SP40).
        // A row counts even if it contains no amount. Page bands are independent.
        bool markDetails = placements.Skip(firstPlacement).Any(p => p.SymbolBeforeDetailsOnly);
        var markedRows = hiddenSections ? tableRows : headerSections || markDetails ? sectionRows : [];
        string markInstance = hiddenSections && formulas.First().Scope.Stem != "Report"
            ? $"CStr(First(Fields!{RdlConverter.RowSentinelDataSetName}.Value, \"{RdlConverter.RowSentinelDataSetName}\"))" : "\"0\"";
        var emptyItems = doc.Descendants().Where(item => ((string?)item.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) == true)
            .ToLookup(item => (string)item.Attribute("Name")!, StringComparer.Ordinal);
        for (int i = 0; i < markedRows.Length; i++)
        {
            var row = markedRows[i];
            if (markDetails && row.Parent?.Parent == detailRows && (string?)row.Element(ns + "Height") != "0pt")
                mainDetailRows.Add(i);
            else if (!hiddenSections && !headerSections) continue;
            // A Details row of zero height that holds a page break prints only when the page breaks after the record. The
            // last row of a group footer is followed by its group's page break when the break has no condition.
            var footerGrouping = row.Parent?.Parent is { } footer && footer.Name == ns + "Footer" && !row.ElementsAfterSelf(ns + "TableRow").Any()
                ? footer.Parent?.Element(ns + "Grouping") : null;
            string breaks = (string?)row.Element(ns + "Height") == "0pt" && row.Descendants(ns + "Rectangle").Elements(ns + "PageBreakAtEnd").Any(IsTrue) ||
                footerGrouping?.Element(ns + "PageBreakAtEnd") is { } atEnd && IsTrue(atEnd) && footerGrouping.Element(ns + "PageBreakCondition") == null ? "1" : "0";
            string mark = $"{prefix}band|{scope.ToString(CultureInfo.InvariantCulture)}|{i.ToString(CultureInfo.InvariantCulture)}|";
            string tag = $"=\"{mark}\" & {markInstance} & \"|\" & CStr(RowNumber(Nothing)) & \"|{breaks}|\"";
            foreach (var item in row.Descendants().Where(e => e.Name == ns + "Textbox" || e.Name == ns + "Rectangle" ||
                         e.Name == ns + "Line" || e.Name == ns + "Image").ToArray())
            {
                if (item.Ancestors(ns + "TableRow").First() != row || (string?)item.Attribute("Name") is not { } name) continue;
                if (item.Element(ns + "ToolTip") == null) item.Add(new XElement(ns + "ToolTip", tag));
                // On an empty dataset the converter prints its copied group and detail rows once.
                foreach (var empty in emptyItems[name + "_NoRows"])
                    if (empty.Element(ns + "ToolTip") == null)
                        empty.Add(new XElement(ns + "ToolTip", mark + "0|1|0|"));
            }
        }

        bool ApplyGrowingFormat(Formula formula, XElement box)
        {
            if (box.Name != ns + "Textbox" || formula.Condition is not { } rule ||
                formula.Check is not { Error: null, RecordLayout: { } layout }) return false;
            if (rule.Property == "Suppress" && formula.Cell?.Rules.Any(r => FormatProperties.IsNumericFormatProperty(r.Property) || r.Property == "BooleanOutput" || FormatProperties.IsTemporalFormatProperty(r.Property)) == true) return false;
            if (box.Element(ns + "CanGrow")?.Value != "true") return rule.Property == "KeepTogether";
            if (!(rule.Property is "Suppress" or "CanGrow" or "KeepTogether" && layout.Numbers == null ||
                rule.Property == "FontSize" && layout.Numbers is [>= 1 and <= 255, >= 1 and <= 255])) return false;

            var inputs = new List<object> { "RowNumber(Nothing)", "(RowNumber(Nothing) = 1)", "(RowNumber(Nothing) = CountRows(\"DataSet1\"))" };
            inputs.Add(formula.Check.Identifiers.Contains("groupnumber") ? PrintGroupNumbers.At(box) : "0");
            inputs.AddRange(formula.Check.Adjacent.Select(neighbor => AdjacentInput(formula.Scope, box, neighbor).Expression));
            PrintConditionalFormats.Plan.ApplyRecordFormat(box, rule, string.Format(CultureInfo.InvariantCulture, layout.Predicate, inputs.ToArray()));
            if (doc.Descendants(ns + "Textbox").FirstOrDefault(b => (string?)b.Attribute("Name") == (string?)box.Attribute("Name") + "_NoRows") is { } empty)
            {
                object[] emptyInputs = inputs.Select((_, i) => (object)(i switch { 0 => "1", 3 => "0", _ => "True" })).ToArray();
                PrintConditionalFormats.Plan.ApplyRecordFormat(empty, rule, string.Format(CultureInfo.InvariantCulture, layout.Predicate, emptyInputs));
            }
            // The field size now contributes to row height. Keep its print event too,
            // so its final style combines this size with any page-dependent font rules.
            return rule.TextElement == null;
        }

        Input AdjacentInput(Scope report, XElement cell, FormulaEngine.AdjacentField neighbor)
        {
            var input = BindInput(report, fields, ns, doc, neighbor.Name, allowCalculated: true);
            string table = (string?)cell.Ancestors(ns + "Table").FirstOrDefault()?.Attribute("Name") ?? "DataSet1";
            string direction = neighbor.Operation.StartsWith("Previous", StringComparison.Ordinal) ? "Previous" : "Next";
            string expression = $"{direction}({input.Expression}, \"{table}\")";
            string key = "\u0001" + neighbor.Operation + ":" + neighbor.Name;
            return neighbor.Operation.EndsWith("IsNull", StringComparison.Ordinal)
                ? new(key, $"IsNothing({expression})", "Boolean", "4:True") : new(key, expression, input.Type, "-1:");
        }
    }

    private void BindPrerequisites()
    {
        var values = placements.Select((p, index) => (index, script: scripts[p.Scripts[0]]))
            .Where(item => item.script.Property == null)
            .ToLookup(item => (item.script.Scope, item.script.Name.ToUpperInvariant()), item => item.index);
        foreach (var placement in placements.Where(p => p.After.Length > 0))
        {
            int scope = scripts[placement.Scripts[0]].Scope;
            placement.Prerequisites = placement.After.Select(name =>
                values[(scope, name.ToUpperInvariant())].ToArray() is { Length: > 0 } matches ? matches :
                throw new NotSupportedException($"EvaluateAfter needs a printed placement of @{name} in this report.")).ToArray();
            // An explicit EvaluateAfter target keeps its original print position. A target that writes through a called
            // formula then also stops the header readers to its left from moving past it (PassedByHeader).
            foreach (int target in placement.Prerequisites.SelectMany(alternatives => alternatives))
                placements[target].HeaderReader = false;
        }
        foreach (var group in placements.Where(p => scripts[p.Scripts[0]].BeforeRecords).GroupBy(p => scripts[p.Scripts[0]].Scope))
        {
            var order = new List<int>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var placement in group) Add(placement);
            initializers.Add(group.Key, order.ToArray());

            void Add(Placement placement)
            {
                int id = placement.Scripts[0];
                string name = scripts[id].Name;
                if (visited.Contains(name)) return;
                if (!pending.Add(name) || pending.Count > 128)
                    throw new NotSupportedException("Circular or excessively nested BeforeReadingRecords dependency.");
                foreach (var alternatives in placement.Prerequisites)
                {
                    var target = placements[alternatives[0]];
                    if (!scripts[target.Scripts[0]].BeforeRecords)
                        throw new NotSupportedException($"@{scripts[id].Name}: BeforeReadingRecords cannot wait for a print-time formula.");
                    Add(target);
                }
                pending.Remove(name);
                visited.Add(name);
                order.Add(id);
            }
        }
    }

    private Input BindInput(Scope scope, XElement[] fields, XNamespace ns, XDocument doc, string name, bool allowCalculated = false)
    {
        if (name.StartsWith('?'))
        {
            var parameter = scope.Definition.Fields.OfType<ParameterField>().FirstOrDefault(p => p.Name.TrimStart('?').Equals(name[1..], StringComparison.OrdinalIgnoreCase));
            if (scope.Stem == "Report" && rangeParameters?.TryGetValue(name[1..], out var range) == true)
                return new(name, "", "", Constant: range);
            var rdlName = parameter == null ? null : RdlConverter.ParameterRdlName(parameter);
            var xml = doc.Descendants(ns + "ReportParameter").FirstOrDefault(e => (string?)e.Attribute("Name") == rdlName);
            if (xml == null || xml.Element(ns + "MultiValue")?.Value == "true") throw new NotSupportedException($"Cannot read the scalar parameter {name}.");
            return new(name, "Parameters!" + rdlName + ".Value", xml.Element(ns + "DataType")?.Value ?? "String");
        }
        string fieldName = reading?.GetValueOrDefault(scope.Layout)?.Columns.TryGetValue(name, out var column) == true ? column : name;
        if (allowCalculated && fieldName.StartsWith('@') && scope.Layout.Formulas.TryGetValue(fieldName[1..], out var formula))
        {
            var check = FormulaEngine.CheckFormulas([formula], functions: scope.Layout.Functions)[0];
            if (check.Variables.Count != 0 || UsesRecord(check) || UsesPage(check) || check.Identifiers.Contains("whileprintingrecords"))
                throw new NotSupportedException($"The value of {name} needs a formula calculated before printing.");
            string expression = FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = "{" + name + "}" });
            var definition = scope.Definition.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name.Equals(fieldName[1..], StringComparison.OrdinalIgnoreCase));
            if (definition == null || !fields.Any(f => f.Element(ns + "Value") != null &&
                expression.Equals("=Fields!" + (string?)f.Attribute("Name") + ".Value", StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException($"Cannot resolve the calculated field {name} in this report.");
            string type = definition.ResultType switch { "Float64" => "Double", "Float32" => "Single", "Currency" => "Decimal", _ => definition.ResultType ?? "String" };
            return new(name, expression[1..], type);
        }
        var matches = fields.Where(e => e.Element(ns + "DataField") is { } data &&
            (data.Value.Equals(fieldName, StringComparison.OrdinalIgnoreCase) || !fieldName.Contains('.') &&
             data.Value.Split('.')[^1].Equals(fieldName, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches.Length != 1) throw new NotSupportedException($"Cannot resolve {name} to one database field in this report.");
        var field = matches[0];
        return new(name, "Fields!" + (string?)field.Attribute("Name") + ".Value", field.Element(ns + "TypeName")?.Value ?? "String");
    }

    // The same logical page range drives the renderer's Page N of M fields.
    // A group footer with Reset Page Number After starts a new range.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LogicalTotalPages")]
    private static extern int LogicalTotalPages(Pages pages, Page page);

    private static FormulaEngine.PrintPosition[] NumberPages(Pages pages)
    {
        var result = new FormulaEngine.PrintPosition[pages.Count];
        for (int start = 0; start < pages.Count;)
        {
            int count = LogicalTotalPages(pages, pages[start]);
            if (count < 1 || count > pages.Count - start) throw new FormatException("The print engine returned an invalid page range.");
            for (int n = 0; n < count; n++) result[start + n] = new(n + 1, count);
            start += count;
        }
        return result;
    }

    internal void Apply(Pages pages, PrintClock clock, List<string> warnings, PrintObjectFlow flow, PrintLineLimits? metrics, bool measuring = false)
    {
        var pageNumbers = pageLabel != null || scripts.Any(s => s.NeedsPage) ? NumberPages(pages) : [];
        if (pageLabel != null)
        {
            for (int n = 0; n < pages.Count; n++)
            {
                var label = pageNumbers[n];
                foreach (var text in pages[n].OfType<PageText>().Where(t => t.Bookmark == pageLabel))
                {
                    text.Bookmark = null!;
                    if (!string.IsNullOrEmpty(text.Text))
                        text.Text = $"Page {label.Number} of {label.Count}";
                }
            }
            if (scripts.Count == 0) return;
        }
        var occurrences = new List<Occurrence>();
        var firstSections = new Dictionary<int, (int Row, int Band)>();
        var sections = new List<SectionMark>();
        try
        {
            for (int n = 0; n < pages.Count; n++)
            {
                Dictionary<int, string>? lastDetails = null;
                bool printedDetails = false;
                var cells = pages[n].Cast<PageItem>().Where(p => p.Tooltip?.StartsWith(prefix, StringComparison.Ordinal) == true)
                    .OrderBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.ItemNumber);
                foreach (var cell in cells)
                {
                    var tag = cell.Tooltip.AsSpan(prefix.Length);
                    if (tag.StartsWith("band|", StringComparison.Ordinal))
                    {
                        tag = tag[5..];
                        int markScope = ReadNumber(ref tag, "report of a section", 0);
                        int band = ReadNumber(ref tag, "group or Details section", 0);
                        int markInstance = ReadNumber(ref tag, "subreport instance of a section", 0);
                        int record = ReadNumber(ref tag, "record number", 0);
                        bool breaks = ReadNumber(ref tag, "page break after a section", 0) == 1;
                        if (markScope == headerScope && band < headerBands) firstSections.TryAdd(n, (record, band));
                        if (markScope == mainScope && mainDetailRows.Contains(band)) printedDetails = true;
                        sections.Add(new(markScope, markInstance, band, record, n, breaks));
                        continue;
                    }
                    bool lastDetail = tag.StartsWith("last|", StringComparison.Ordinal);
                    if (lastDetail) tag = tag[5..];
                    int separator = tag.IndexOf('|');
                    if (separator < 0 || !int.TryParse(tag[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out int id) || (uint)id >= (uint)placements.Count)
                        throw new FormatException("The renderer could not identify a print formula placement.");
                    tag = tag[(separator + 1)..];
                    if (lastDetail)
                    {
                        (lastDetails ??= [])[id] = tag.ToString();
                        printedDetails = true;
                        continue;
                    }
                    string? detail = lastDetails?.GetValueOrDefault(id);
                    if (detail != null) tag = detail.AsSpan();
                    var values = new Dictionary<string, object?>();
                    var site = placements[id];
                    int instance = site.ChildInstance ? ReadNumber(ref tag, "subreport instance", 1) : 0;
                    int row = site.HasRowNumber ? ReadNumber(ref tag, "record number", 0) : 0;
                    bool breakAfter = site.HiddenRecords && ReadNumber(ref tag, "page break after the record", 0) == 1;
                    if (site.SectionRow >= 0) firstSections.TryAdd(n, (row, site.SectionRow));
                    int recordCount = site.NeedsRecord ? ReadNumber(ref tag, "record count", 0) : 0;
                    foreach (var input in site.Inputs)
                    {
                        if (input.Constant != null) { values.Add(input.Name, input.Constant); continue; }
                        int colon = tag.IndexOf(':');
                        if (colon < 0 || !int.TryParse(tag[..colon], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int length)
                            || length < -1 || length > tag.Length - colon - 1) throw new FormatException($"Could not read {input.Name} at its print position.");
                        tag = tag[(colon + 1)..];
                        values.Add(input.Name, length < 0 ? null : Scalar(tag[..length].ToString(), input.Type));
                        if (length >= 0) tag = tag[length..];
                    }
                    if (!tag.IsEmpty) throw new FormatException("The renderer returned unexpected print formula inputs.");
                    // A null input leaves the formatter with no replacement text.
                    // Clear any amount the renderer took from the next page.
                    if (detail != null && values[PlacedNumber] == null && cell is PageText footer)
                        footer.Text = "";
                    occurrences.Add(new(cell, id, instance, n, row, recordCount, values, breakAfter,
                        printedDetails && site.SymbolBeforeDetailsOnly));
                    printedDetails |= site.MainDetail;
                }
            }
            if (occurrences.Count == 0) return;
            var events = new List<FormulaEngine.PrintEvent>();
            var cellsToFormat = new List<(Occurrence Printed, int[] Results)>();
            var lastValues = new Dictionary<(int Scope, int Instance, string Name), int>();
            var repeatedValues = new Dictionary<(int Scope, int Instance, string Name, int Section, int Page, int Row), int>();
            var started = new HashSet<(int Scope, int Instance)>();
            // A called formula runs once in each report section and record, before the first field there that names it.
            var calls = new Dictionary<(int Scope, int Instance, string Name, int Band, int Page, int Row), int>();
            var latest = new Dictionary<(int Scope, int Instance, string Name, int Page, int Row), int>();
            var redisplay = new Dictionary<int, List<(Occurrence Printed, int Slot)>>();
            var order = EvaluationOrder(occurrences, firstSections).ToList();
            var headerCalls = order.Select((o, index) => (o, index)).Where(x => placements[x.o.Placement] is { HeaderReader: true, CallsByScript.Count: > 0 })
                .ToLookup(x => (ScopeOf(x.o), x.o.Instance, x.o.Page, x.o.Row), x => x.index);
            BuildEvents();
            string? failure = null;
            var computed = FormulaEngine.EvaluatePrintEvents(scripts, layouts, events, clock,
                error => failure ??= error.Message, oneSymbolScripts.ContainsKey);

            void BuildEvents()
            {
                if (readingScopes.ContainsKey(mainScope) || initializers.ContainsKey(mainScope))
                {
                    var parent = occurrences.FirstOrDefault(o => scripts[placements[o.Placement].Scripts[0]].Scope == mainScope);
                    Start(mainScope, 0, parent?.Values ?? []);
                }
                for (int i = 0; i < order.Count; i++)
                {
                    var printed = order[i];
                    var site = placements[printed.Placement];
                    Start(ScopeOf(printed), printed.Instance, printed.Values);
                    int slot = Evaluate(printed, -1);
                    // SP40 shows the page header's later run of a called formula in a first-record field that only calls it.
                    int last = !site.LateDisplay ? -1 : headerCalls[(ScopeOf(printed), printed.Instance, printed.Page, printed.Row)]
                        .LastOrDefault(j => j > i && placements[order[j].Placement].Helpers.Any(h => site.Helpers.Any(own => own.Script == h.Script)), -1);
                    if (last > i)
                    {
                        if (!redisplay.TryGetValue(last, out var waiting)) redisplay.Add(last, waiting = []);
                        waiting.Add((printed, slot));
                    }
                    if (redisplay.Remove(i, out var shown))
                        foreach (var (again, at) in shown) Evaluate(again, at);
                }
            }

            int ScopeOf(Occurrence o) => scripts[placements[o.Placement].Scripts[0]].Scope;

            // Each field and each conditional format can call its own formulas. Run these immediately before
            // their caller and retain the result index for each value/format independently.
            int Evaluate(Occurrence printed, int slot)
            {
                var site = placements[printed.Placement];
                bool redisplaying = slot >= 0;
                var result = new int[site.Scripts.Length];
                for (int i = 0; i < site.Scripts.Length; i++)
                {
                    int id = site.Scripts[i];
                    if (staticScripts.Contains(id)) { result[i] = StaticResult; continue; }
                    var script = scripts[id];
                    var key = (script.Scope, printed.Instance, Name: script.Name.ToUpperInvariant());
                    var position = (script.Scope, printed.Instance, key.Name, site.Section, printed.Page, printed.Row);
                    var callPosition = (script.Scope, printed.Instance, key.Name, site.Band, printed.Page, printed.Row);
                    bool placedCallee = script.Property == null && (helperScripts.ContainsKey((script.Scope, key.Name)) || embeddedNames.Contains((script.Scope, key.Name)));
                    if (script.BeforeRecords) { result[i] = lastValues[key]; continue; }
                    if (site.RepeatedValue && script.Property == null && !redisplaying && repeatedValues.TryGetValue(position, out int repeated))
                    {
                        result[i] = repeated;
                        continue;
                    }
                    if (placedCallee && !redisplaying && calls.TryGetValue(callPosition, out int cached))
                    {
                        result[i] = cached;
                        if (site.Ordered) lastValues[key] = cached;
                        continue;
                    }

                    var earlier = Inputs(script, printed.Instance);
                    if (site.CallsByScript.TryGetValue(id, out var dependencies))
                    {
                        RunHelpers(dependencies.Helpers, site.Band, printed, redisplaying);
                        earlier = Called(dependencies.Callees, script.Scope, printed, earlier);
                    }
                    // Several different named fields may share this textbox. Give each run's condition the
                    // typed result of its own field, before applying its printable number or date format.
                    if (script.Current != null && textElements.TryGetValue(id, out var element) && element.PrintedName is { } named)
                        (earlier ??= [])[named] = calls[(script.Scope, printed.Instance, named.ToUpperInvariant(), site.Band, printed.Page, printed.Row)];
                    bool hasPlacedValue = i > 0 && scripts[site.Scripts[0]].Property == null && !textElements.ContainsKey(site.Scripts[0]) && script.Current != null;
                    if (hasPlacedValue && script.Current!.StartsWith('@'))
                    {
                        (earlier ??= [])[script.Current[1..]] = result[0];
                        hasPlacedValue = false;
                    }
                    result[i] = events.Count;
                    if (site.RepeatedValue && script.Property == null) repeatedValues[position] = result[i];
                    if (placedCallee)
                    {
                        calls[callPosition] = result[i];
                        latest[(script.Scope, printed.Instance, key.Name, printed.Page, printed.Row)] = result[i];
                    }
                    if (site.Ordered && script.Property == null) lastValues[key] = result[i];
                    events.Add(new(id, printed.Instance, printed.Values, hasPlacedValue ? result[0] : null, earlier,
                        Page: script.NeedsPage ? pageNumbers[printed.Page] : null,
                        Record: script.NeedsRecord ? new(Math.Max(1, printed.Row), printed.RecordCount) : null));
                }
                if (redisplaying) cellsToFormat[slot] = (printed, result);
                else { slot = cellsToFormat.Count; cellsToFormat.Add((printed, result)); }
                return slot;
            }

            void RunHelpers(HelperScript[] dependencies, int band, Occurrence printed, bool redisplaying)
            {
                foreach (var helper in dependencies)
                {
                    var callee = scripts[helper.Script];
                    string name = callee.Name.ToUpperInvariant();
                    var address = (callee.Scope, printed.Instance, name, band, printed.Page, printed.Row);
                    var last = (callee.Scope, printed.Instance, name, printed.Page, printed.Row);
                    if (calls.ContainsKey(address) && !redisplaying) continue;
                    if (redisplaying && !helper.CanRedisplay) continue;
                    var nested = Called(helper.Callees, callee.Scope, printed);
                    // When a later page-header call updated the leaf, re-read its value through each pure
                    // intermediate alias. The state-changing leaf itself keeps its last print result.
                    if (redisplaying && latest.TryGetValue(last, out int seen) && nested!.Values.All(index => index <= seen)) continue;
                    calls[address] = latest[last] = events.Count;
                    events.Add(new(helper.Script, printed.Instance, printed.Values, EarlierValues: nested,
                        Page: callee.NeedsPage ? pageNumbers[printed.Page] : null,
                        Record: callee.NeedsRecord ? new(Math.Max(1, printed.Row), printed.RecordCount) : null));
                }
            }

            // The caller reads the latest run of each formula it names at this print position.
            Dictionary<string, int>? Called(string[] callees, int scope, Occurrence printed, Dictionary<string, int>? values = null)
            {
                foreach (string name in callees)
                    (values ??= [])[name] = latest.TryGetValue((scope, printed.Instance, name.ToUpperInvariant(), printed.Page, printed.Row), out int index)
                        ? index : throw new FormatException($"@{name} has not run at this print position.");
                return values;
            }

            Dictionary<string, int>? Inputs(FormulaEngine.PrintScript script, int instance) =>
                script.OrderedInputs?.ToDictionary(n => n[1..], n =>
                    lastValues.TryGetValue((script.Scope, instance, n[1..].ToUpperInvariant()), out int index) ? index :
                    throw new FormatException($"EvaluateAfter could not read the evaluated value of {n}."));

            void Start(int scope, int instance, Dictionary<string, object?> values)
            {
                if (!started.Add((scope, instance))) return;
                if (readingScopes.TryGetValue(scope, out var entry) && entry.Plan.Invocations.TryGetValue(instance, out var records))
                {
                    int start = events.Count;
                    foreach (var record in records)
                        events.Add(record with { Script = entry.ScriptOffset + record.Script, Instance = instance,
                            EarlierValues = record.EarlierValues?.ToDictionary(p => p.Key, p => start + p.Value) });
                }
                if (!initializers.TryGetValue(scope, out var order)) return;
                foreach (int id in order)
                {
                    var script = scripts[id];
                    var earlier = Inputs(script, instance);
                    lastValues[(scope, instance, script.Name.ToUpperInvariant())] = events.Count;
                    events.Add(new(id, instance, values, EarlierValues: earlier));
                }
            }
            bool Missing(int index) => index != StaticResult && computed[index].ValueKind == JsonValueKind.Undefined;
            JsonElement Result(int index) => index == StaticResult || Missing(index) ? DefaultAttribute : computed[index];
            if (failure != null)
            {
                // Count each format once per placement, even when a cell spans pages.
                var dropped = cellsToFormat.SelectMany(cell => cell.Results).Where(Missing)
                    .ToLookup(index => oneSymbolScripts.GetValueOrDefault(events[index].Script));
                if (dropped.Count == 0) warnings.Add($"Print variables: dropped 0 print-time formats. {failure}");
                foreach (var group in dropped)
                {
                    int count = group.Count();
                    string prefix = group.Key is string name
                        ? $"{name}: print preview uses the saved One symbol per page setting, because the print-time formulas fail with its formula: "
                        : "Print variables: ";
                    string warning = $"{prefix}dropped {count} print-time format{(count == 1 ? "" : "s")}. {failure}";
                    if (!warnings.Contains(warning)) warnings.Add(warning);
                }
            }
            var changes = new List<Action>();
            // Compare the raw field value in print order, including records for which the condition was false.
            // A new page, group or linked subreport starts a fresh run of values.
            var previous = new Dictionary<(int Placement, int Instance), (int Page, object? Group, object? Value)>();
            // One symbol per page (SAP SP40): the first value of a field on a page, in each subreport instance, uses up the
            // page's currency symbol, also when it shows none (suppressed, null, a suppressed zero or symbol type None).
            var occurrenceOnPage = new HashSet<(int Placement, int Instance, int Page)>();
            if (!measuring) CountHiddenRecords(occurrences, sections, occurrenceOnPage);
            foreach (var (printed, indices) in cellsToFormat)
            {
                var site = placements[printed.Placement];
                bool repeated = false;
                if (site.DuplicateRule?.Field is string field)
                {
                    object? raw = scripts[site.Scripts[0]].Property == null ? DuplicateValue(Result(indices[0])) : printed.Values.GetValueOrDefault(field);
                    var group = printed.Values.GetValueOrDefault(PrintGroupNumbers.Input);
                    var key = (printed.Placement, printed.Instance);
                    repeated = previous.TryGetValue(key, out var last) && (measuring || last.Page == printed.Page) &&
                        Equals(last.Group, group) && SameDuplicateValue(last.Value, raw);
                    previous[key] = (printed.Page, group, raw);
                }
                bool hidden = site.Suppressed || printed.Values.GetValueOrDefault(SuppressedCell) is true;
                bool laterOnPage = !measuring && (printed.SymbolUsedByDetails ||
                    !occurrenceOnPage.Add((printed.Placement, printed.Instance, printed.Page)));
                foreach (var cell in flow.Pieces(printed.Item))
                {
                    var format = new PrintedCellFormat(cell, hidden);
                    for (int i = 0; i < site.Scripts.Length; i++)
                    {
                        int id = site.Scripts[i];
                        var script = scripts[id];
                        if (savedLayoutDefaults.Contains(id)) continue;
                        // A missing display string must leave the field's original text in place.
                        if (script.Property is null or "DisplayString" && Missing(indices[i])) continue;
                        if (script.Property == "SuppressDuplicate")
                        {
                            if (repeated) format.SuppressDuplicate(Result(indices[i]), site.DuplicateRule!.DuplicateDefault);
                        }
                        else if (numberFormats.TryGetValue(id, out var numberField))
                        {
                            decimal? amount = scripts[site.Scripts[0]].Property == null
                                ? Result(indices[0]) is { ValueKind: JsonValueKind.Number } raw && raw.TryGetDecimal(out decimal value) ? value : null
                                : printed.Values.GetValueOrDefault(PlacedNumber) as decimal?;
                            format.SetNumericFormat(numberField, script.Property!, Result(indices[i]), amount);
                        }
                        else if (booleanFormats.TryGetValue(id, out var booleanField))
                        {
                            bool? flag = scripts[site.Scripts[0]].Property == null
                                ? Result(indices[0]).ValueKind is JsonValueKind.True or JsonValueKind.False ? Result(indices[0]).GetBoolean() : null
                                : printed.Values.GetValueOrDefault(PlacedBoolean) as bool?;
                            format.SetBooleanFormat(booleanField, Result(indices[i]), flag);
                        }
                        else if (temporalFormats.TryGetValue(id, out var temporalField))
                        {
                            DateTime? dt = null;
                            if (scripts[site.Scripts[0]].Property == null)
                            {
                                var raw = Result(indices[0]);
                                if (raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("iso", out var iso) && iso.ValueKind == JsonValueKind.String &&
                                    TemporalDisplay.TryParseTemporal(iso.GetString(), out var parsed))
                                    dt = parsed;
                                else if (raw.ValueKind == JsonValueKind.String && TemporalDisplay.TryParseTemporal(raw.GetString(), out var parsedStr))
                                    dt = parsedStr;
                            }
                            else if (printed.Values.GetValueOrDefault(PlacedTemporal) is DateInput di &&
                                TemporalDisplay.TryParseTemporal(di.date, out var parsedInput))
                            {
                                dt = parsedInput;
                            }
                            format.SetTemporalFormat(temporalField, script.Property!, Result(indices[i]), dt);
                        }
                        else if (textElements.TryGetValue(id, out var element)) format.SetElement(element, script.Property, Result(indices[i]));
                        else if (script.Property != null) format.Set(script.Property, Result(indices[i]), hyperlinkScripts.GetValueOrDefault(id), dropShadowDefaults.GetValueOrDefault(id));
                        else
                        {
                            var value = Format(Result(indices[i]), cell.SI._Format, cell.SI.Language);
                            if (!tabScripts.Contains(id))
                            {
                                format.Text = value;
                                if (Result(indices[i]).ValueKind == JsonValueKind.Number) format.PlaceAsNumber();
                            }
                            if (!measuring && drilldowns?.UsesCaption(cell, script.Name) == true)
                                changes.Add(() => drilldowns.CalculatedCaptions[cell] = value);
                        }
                    }
                    format.FinishNumber(laterOnPage);
                    changes.Add(() => format.Apply(flow, metrics, measuring));
                }
            }
            foreach (var change in changes) change();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidDataException or OverflowException)
        {
            warnings.Add("Print variables: " + ex.Message);
        }
        finally
        {
            // Tooltip strings can contain report data. Always discard these internal markers.
            for (int i = 0; i < pages.Count; i++)
                foreach (PageItem item in pages[i])
                    if (item.Tooltip?.StartsWith(prefix, StringComparison.Ordinal) == true) item.Tooltip = "";
        }
    }

    private static object? DuplicateValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        JsonValueKind.Null => null,
        _ => value.GetRawText()
    };

    private static bool SameDuplicateValue(object? previous, object? current) =>
        previous is string a && current is string b
            ? a.AsSpan().TrimEnd().Equals(b.AsSpan().TrimEnd(), StringComparison.OrdinalIgnoreCase)
            : Equals(previous, current);

    // The condition under which the page breaks after a Details record, or null when it never does. A stored New Page
    // After is a page break on the record's Details grouping, which breaks after every record without a condition. A
    // stored New Page Before is a page break at the start of that grouping: every record but the first starts a page, so
    // the page also breaks after every record (SAP SP40 dx_detnpb_hide_a2: a hidden R2 uses up the symbol of R3's page).
    // A New Page After or New Page Before formula is a hidden zero-height row with a page break, shown when the formula
    // is true; the rows after the record's own row break the page before the next record.
    private static string? BreakAfterRecord(XElement cell, XNamespace ns)
    {
        var conditions = new List<string>();
        var row = cell.Ancestors(ns + "TableRow").FirstOrDefault();
        foreach (var next in row?.ElementsAfterSelf(ns + "TableRow") ?? [])
        {
            if ((string?)next.Element(ns + "Height") != "0pt" || !next.Elements(ns + "TableCells").Elements(ns + "TableCell")
                .Elements(ns + "ReportItems").Elements(ns + "Rectangle").Elements(ns + "PageBreakAtEnd").Any(IsTrue)) continue;
            string hidden = next.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim() ?? "";
            if (hidden.StartsWith('=')) conditions.Add("Not (" + hidden[1..] + ")");
            else if (!string.Equals(hidden, "true", StringComparison.OrdinalIgnoreCase)) conditions.Add("True");
        }
        var grouping = cell.Ancestors(ns + "Details").FirstOrDefault()?.Element(ns + "Grouping");
        if (grouping?.Element(ns + "PageBreakAtEnd") is { } atEnd && IsTrue(atEnd))
        {
            string? condition = grouping.Element(ns + "PageBreakCondition")?.Value.Trim();
            if (string.IsNullOrEmpty(condition)) conditions.Add("True");
            else if (condition.StartsWith('=')) conditions.Add(condition[1..]);
            else if (!string.Equals(condition, "false", StringComparison.OrdinalIgnoreCase)) conditions.Add("True");
        }
        if (grouping?.Element(ns + "PageBreakAtStart") is { } atStart && IsTrue(atStart) && grouping.Element(ns + "PageBreakCondition") == null)
            conditions.Add("True");
        return conditions.Count == 0 ? null : string.Join(" OrElse ", conditions.Select(c => "(" + c + ")"));
    }

    private static bool IsTrue(XElement element) => string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    // A Details record that a Suppress formula of its section hides prints no field, but in SAP SP40 it still uses up the
    // page's currency symbol, on the page where SAP formats it: the page of the last section printed before it in print
    // order (a group header or footer, or an earlier record), or the next page when the page breaks after that section (a
    // record's New Page After, a group's unconditional break after its footer). A natural page break keeps it on the
    // earlier page. Only a page where no earlier value of the field printed changes: the first value printed there then
    // shows no symbol. A record with no printed section before it in its report or subreport instance counts on the page
    // of the next printed record. A section is seen through any of its items without a print formula of its own.
    private void CountHiddenRecords(List<Occurrence> occurrences, List<SectionMark> marks, HashSet<(int Placement, int Instance, int Page)> used)
    {
        foreach (var run in occurrences.Where(o => placements[o.Placement].HiddenRecords).GroupBy(o => (o.Placement, o.Instance)))
        {
            var site = placements[run.Key.Placement];
            int scope = scripts[site.Scripts[0]].Scope;
            var printed = run.OrderBy(o => o.Row).ToList();
            var sections = marks.Where(m => m.Scope == scope && m.Instance == run.Key.Instance)
                .Concat(printed.Select(o => new SectionMark(scope, o.Instance, site.SectionOrder, o.Row, o.Page, o.BreakAfter)))
                .OrderBy(m => m.Row).ThenBy(m => m.Order).ThenBy(m => m.Page).ThenBy(m => m.BreakAfter).ToList();
            int last = -1;
            for (int i = 0, row = 1; i < printed.Count; row = printed[i++].Row + 1)
                for (; row < printed[i].Row; row++)
                {
                    // The record's section follows the group headers that start at it and the sections of earlier records.
                    while (last + 1 < sections.Count && (sections[last + 1].Row < row || sections[last + 1].Row == row && sections[last + 1].Order < site.SectionOrder))
                        last++;
                    var before = last < 0 ? null : sections[last];
                    int page = before == null ? printed[i].Page : before.BreakAfter ? before.Page + 1 : before.Page;
                    // On the page of the record printed before it, the symbol is already used up.
                    if (i == 0 || page != printed[i - 1].Page) used.Add((run.Key.Placement, run.Key.Instance, page));
                }
        }
    }

    private static int ReadNumber(ref ReadOnlySpan<char> tag, string name, int minimum)
    {
        int end = tag.IndexOf('|');
        if (end < 0 || !int.TryParse(tag[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < minimum)
            throw new FormatException($"The renderer could not identify the {name} at this placement.");
        tag = tag[(end + 1)..];
        return number;
    }

    // SAP formats a detail field from the values evaluated for that record. Move only pure
    // sizing readers. The relative order of value formulas and other side effects is preserved.
    private List<Occurrence> AfterRecordValues(List<Occurrence> records)
    {
        (int Scope, int Instance, int Section, int Page, int Row) Key(Occurrence o)
        {
            var site = placements[o.Placement];
            return (scripts[site.Scripts[0]].Scope, o.Instance, site.Section, o.Page, o.Row);
        }

        var result = new List<Occurrence>(records.Count);
        var deferred = new List<Occurrence>();
        for (int start = 0; start < records.Count;)
        {
            var key = Key(records[start]);
            int end = start, lastValue = -1;
            // A linked subreport can change Shared variables even within one parent row.
            // Keep the reader on its side of each section or report-instance boundary.
            while (end < records.Count && Key(records[end]) == key)
            {
                var site = placements[records[end].Placement];
                int script = site.Scripts[0];
                if (site.Ordered && scripts[script].Property == null && !tabScripts.Contains(script)) lastValue = end;
                end++;
            }
            for (int i = start; i < end; i++)
            {
                var occurrence = records[i];
                if (i < lastValue && placements[occurrence.Placement].AfterDetailValues) deferred.Add(occurrence);
                else result.Add(occurrence);
                if (i == lastValue && deferred.Count != 0)
                {
                    result.AddRange(deferred);
                    deferred.Clear();
                }
            }
            start = end;
        }
        return result;
    }

    private IEnumerable<Occurrence> HeaderAfterFirstSection(List<Occurrence> printed, Dictionary<int, (int Row, int Band)> firstSections)
    {
        foreach (var physicalPage in printed.GroupBy(o => o.Page))
        {
            var page = physicalPage.ToList();
            if (firstSections.TryGetValue(physicalPage.Key, out var first))
            {
                bool InFirstSection(Occurrence o) => IsMain(o) && o.Row == first.Row && placements[o.Placement].SectionRow == first.Band;
                int lastInSection = page.FindLastIndex(InFirstSection);
                // A page starting with a continuation can have no script until a later record.
                int firstHeader = page.FindIndex(o => IsHeader(o) && o.Row == first.Row);
                if (firstHeader >= 0 && firstHeader < lastInSection)
                {
                    var span = page.GetRange(firstHeader, lastInSection - firstHeader + 1);
                    // A child can write a Shared variable between two placements in the parent.
                    if (span.All(o => IsMain(o) && (placements[o.Placement].PassedByHeader || InFirstSection(o))))
                    {
                        int index = firstHeader;
                        foreach (var item in span.Where(o => !IsHeader(o))) page[index++] = item;
                        foreach (var item in span.Where(IsHeader)) page[index++] = item;
                    }
                }
            }
            foreach (var item in page) yield return item;
        }

        bool IsMain(Occurrence o) => o.Instance == 0 && scripts[placements[o.Placement].Scripts[0]].Scope == mainScope;
        bool IsHeader(Occurrence o) => IsMain(o) && placements[o.Placement].HeaderReader;
    }

    private IEnumerable<Occurrence> EvaluationOrder(List<Occurrence> printed, Dictionary<int, (int Row, int Band)> firstSections)
    {
        // Reorder only within a contiguous native details band and record. A child report or a new row is
        // a print boundary even if its text shares the same physical line.
        if (placements.Any(p => p.NativeOrder >= 0))
        {
            for (int start = 0; start < printed.Count;)
            {
                var first = printed[start];
                var firstSite = placements[first.Placement];
                int end = start + 1;
                if (firstSite.NativeOrder >= 0)
                {
                    while (end < printed.Count)
                    {
                        var next = printed[end];
                        var site = placements[next.Placement];
                        if (site.NativeOrder < 0 || site.Band != firstSite.Band || next.Row != first.Row || next.Page != first.Page ||
                            next.Instance != first.Instance || scripts[site.Scripts[0]].Scope != scripts[firstSite.Scripts[0]].Scope) break;
                        end++;
                    }
                    if (end > start + 1)
                    {
                        var row = printed.GetRange(start, end - start).OrderBy(o => placements[o.Placement].NativeOrder).ToArray();
                        for (int i = 0; i < row.Length; i++) printed[start + i] = row[i];
                    }
                }
                start = end;
            }
        }
        if (placements.Any(p => p.HeaderReader)) printed = HeaderAfterFirstSection(printed, firstSections).ToList();
        if (placements.Any(p => p.AfterDetailValues)) printed = AfterRecordValues(printed);
        if (!placements.Any(p => p.Prerequisites.Length > 0)) return printed;
        var byRow = printed.Select((o, index) => (o, index)).Where(x => placements[x.o.Placement].Ordered)
            .ToLookup(x => (x.o.Placement, x.o.Instance, x.o.Page, x.o.Row), x => x.index);
        var output = new List<Occurrence>(printed.Count);
        var seen = new HashSet<(int Placement, int Instance)>();
        var state = new byte[printed.Count];
        for (int i = 0; i < printed.Count; i++) Visit(i, 0);
        return output;

        void Visit(int index, int depth)
        {
            if (state[index] == 2) return;
            var record = printed[index];
            var site = placements[record.Placement];
            if (state[index] == 1 || depth > 128) throw new FormatException("Circular or excessively nested EvaluateAfter dependency.");
            state[index] = 1;
            foreach (var alternatives in site.Prerequisites)
            {
                var script = scripts[placements[alternatives[0]].Scripts[0]];
                if (script.BeforeRecords) continue;
                var sameRow = alternatives.Where(target => placements[target].Section == site.Section)
                    .SelectMany(target => byRow[(target, record.Instance, record.Page, record.Row)]).DefaultIfEmpty(-1).Min();
                if (sameRow >= 0) Visit(sameRow, depth + 1);
                else if (!alternatives.Any(target => placements[target].Section != site.Section && seen.Contains((target, record.Instance))))
                    throw new FormatException($"EvaluateAfter could not find @{script.Name} at this print position.");
            }
            output.Add(record);
            seen.Add((record.Placement, record.Instance));
            state[index] = 2;
        }
    }

    private static object Scalar(string value, string type) => type switch
    {
        "Byte" or "Int16" or "Int32" or "Int64" or "Integer" or "Single" or "Double" or "Float" =>
            double.Parse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture),
        "Decimal" => decimal.Parse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture),
        "Boolean" => value == "1" ? true : value == "0" ? false : bool.Parse(value),
        "DateTime" => new DateInput(value.Replace('T', ' ')),
        "String" => value,
        _ => throw new FormatException($"Unsupported print formula input type {type}.")
    };

    internal static string Format(JsonElement value, string? format, string? language)
    {
        var culture = string.IsNullOrWhiteSpace(language) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(language);
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble().ToString(format, culture),
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Object when value.TryGetProperty("iso", out var iso) => string.IsNullOrEmpty(format) ?
                value.GetProperty("display").GetString()! : DateTime.ParseExact(iso.GetString()!, "yyyy-MM-ddTHH:mm:ss",
                    CultureInfo.InvariantCulture).ToString(format, culture),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            JsonValueKind.Null => "",
            _ => throw new FormatException("The placed print formula must return a scalar value.")
        };
    }
}
