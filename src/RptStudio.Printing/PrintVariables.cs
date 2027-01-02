using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;
using static RptStudio.Printing.PrintVariableValues;

namespace RptStudio.Printing;

// Collect the placements that survived pagination, including each linked subreport instance.
// Shared variables span the print job. Globals belong to one main report or linked child invocation.
internal sealed partial class PrintVariables
{
    private sealed record Scope(string Stem, ReportDefinition Definition, ReportLayout Layout);
    private sealed record Formula(Scope Scope, string Name, ReportFormula Source, FormulaEngine.Check Check,
        PrintConditionalFormats.ConditionalCell? Cell = null, PrintConditionalFormats.PrintCondition? Condition = null, PrintDrilldowns.TabField? Tab = null)
    {
        internal string[] Dependencies { get; set; } = [];
        // Every named formula this script evaluates at its print position, callees first, and its direct calls.
        // Check then also holds their variables, identifiers and inputs. Own is the check of the caller's text alone.
        internal PrintFormulaCalls.Helper[] Helpers { get; init; } = [];
        internal string[] Callees { get; init; } = [];
        internal FormulaEngine.Check? OwnCheck { get; init; }
        internal FormulaEngine.Check Own => OwnCheck ?? Check;
        // Why print preview cannot run the formulas this one calls.
        internal string? CallError { get; init; }
        internal bool EmbeddedValue => Condition?.Property == PrintTextElements.PrintedValue;
    }
    // The formula that is being placed.
    private Formula? marking;
    // The first printed value that divides by zero.
    internal string? DivisionError { get; private set; }

    private sealed record HelperScript(int Script, string[] Callees, bool CanRedisplay);
    private sealed record Calls(HelperScript[] Helpers, string[] Callees);
    private sealed record VariableKey(string? Report, string Name);
    private sealed record Placement(int[] Scripts, Input[] Inputs, bool ChildInstance, bool Ordered, bool NeedsRecord, int Section, string[] After)
    {
        internal int[][] Prerequisites { get; set; } = [];
        internal bool AfterDetailValues { get; init; }
        internal bool RepeatedValue { get; init; }
        internal bool Suppressed { get; init; }
        internal float? EmptyFillHeight { get; init; }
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
        bool BreakAfter = false, bool SymbolUsedByDetails = false, int GroupBreakStartRow = 0);
    // A printed row of a group header, Details or group footer section: its report scope and subreport instance, its place
    // among the table's rows in print order (group headers outermost first, Details, group footers innermost first), its
    // record number and page, and whether a page break follows it.
    private sealed record SectionMark(int Scope, int Instance, int Order, int Row, int Page, bool BreakAfter);

    // An unframed table textbox inherits the full row height. A fixed empty text
    // object in a group band paints only its own height, including on a repeat.
    // Keep the row for pagination and leave positioned boxes and band fills alone.
    private static float? EmptyFillHeight(XElement cell, Section? band, Formula[] formulas)
    {
        if (band is not { Type: SectionType.GroupHeader or SectionType.GroupFooter, BackColor: null, BackColorFormula: null } ||
            cell.Parent?.Parent?.Name.LocalName != "TableCell" || formulas.Length != 1) return null;
        if (formulas[0].Condition is not { Property: "BackColor", Object: TextObject { Text.Length: 0 } text } ||
            text.Bounds is not { Top: 0, Height: > 0 } || text.Format is not { CanGrow: false, DropShadow: false,
                BorderLeft: 0, BorderRight: 0, BorderTop: 0, BorderBottom: 0 }) return null;
        return text.Bounds.Height / 20f;
    }

    private static string? ValueSource(ReportObject obj) => PrintFormulaCalls.ValueSource(obj);

    // On an empty report no record exists to carry the value of an implicit constant to its heading.
    private static bool BeforeRecords(Formula f) => f.Condition == null && (f.Check.Identifiers.Contains("beforereadingrecords") ||
        ReadTimeFormulas.ConstantGlobalArray(f.Check));
    private static IEnumerable<VariableKey> Variables(Formula formula, bool assignedOnly = false, bool sized = false) => formula.Check.Variables
        .Where(v => !assignedOnly || v.Assigned || sized && v.Kind is >= 15 and <= 27).Select(v => new VariableKey(v.Scope == 0 ? null : formula.Scope.Stem, v.Name.ToUpperInvariant()));

    // The bound parameter belongs to this child placement. The record prepass only has the report defaults.
    private static bool NeedsBoundSelection(Formula formula) => FormulaDependencies.UsesSelectionText(formula.Check) &&
        (formula.Tab != null || FormulaDependencies.UsesPage(formula.Check) || formula.Scope.Stem != "Report" && formula.Check.References.Any(r => r.Name.StartsWith('?')));

    private sealed record Input(string Name, string Expression, string Type, string? EmptyRecord = null, object? Constant = null);
    private const string Marker = "RptVariable";
    private const string SuppressedCell = "\u0002SuppressedCell";
    // The value that the object of a condition prints, for CurrentFieldValue: an amount, and the total of a placed summary.
    private const string PlacedAmount = "\u0002PlacedAmount", PlacedTotal = "\u0002PlacedTotal";
    private readonly string prefix = Marker + Guid.NewGuid().ToString("N") + "|";
    internal static bool IsMarked(string? tooltip) => tooltip?.StartsWith("=\"" + Marker, StringComparison.Ordinal) == true;
    private readonly List<FormulaEngine.PrintScript> scripts = [];
    private readonly List<ReportLayout> layouts = [];
    // The start of a message about a formula of each scope.
    private readonly List<string> subreports = [];
    private readonly List<Placement> placements = [];
    // A tracked placement has its writer's name, or null for a reader of the same balance.
    private readonly Dictionary<int, string?> detailBalances = [];
    private readonly Dictionary<int, int[]> initializers = [];
    private readonly HashSet<(string Stem, string Name)> evaluatedFields = [];
    private readonly HashSet<int> tabScripts = [];
    private readonly HashSet<int> retainRenderedValues = [];
    // Stored settings use the field's default on every record.
    private readonly HashSet<int> staticScripts = [];
    private const int StaticResult = -1;
    // One symbol per page formulas, with the name of their field.
    private readonly Dictionary<int, string> oneSymbolScripts = [];
    private static readonly JsonElement DefaultAttribute = JsonDocument.Parse("{\"default\":true}").RootElement.Clone();
    private readonly Dictionary<int, ObjectLinkFormat> hyperlinkScripts = [];
    private readonly Dictionary<int, bool> dropShadowDefaults = [];
    private readonly Dictionary<int, PrintDisplayTarget> displayFormats = [];
    private readonly Dictionary<ReportDefinition, HashSet<string>> sharedColumns = [];
    private readonly Dictionary<int, PrintTextElements.ElementStyle> textElements = [];
    private readonly HashSet<(int Scope, string Name)> embeddedNames = [];
    private readonly Dictionary<(int Scope, string Name), int> helperScripts = [];
    // The scope whose group header and Details rows set the page header's evaluation boundary, and how many such rows it has.
    private int headerScope = -1;
    private int headerBands;
    private readonly HashSet<int> mainDetailRows = [];
    private readonly Dictionary<PageItem, SectionMark> preReadBandMarks = [];
    private PrintDrilldowns? drilldowns;
    private int mainScope = -1;
    private IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading;
    private readonly Dictionary<int, (ReadTimeFormulas Plan, int ScriptOffset)> readingScopes = [];
    private IReadOnlyDictionary<string, object?>? rangeParameters;
    private HashSet<string>? neighborColumns;
    private string? pageLabel;
    // The number format and language of each total page count that stands alone.
    private readonly List<(string? Format, string? Language)> pageCounts = [];
    // Stand for the page number and the page count until the pages are complete.
    // The converter's expression for the special field.
    private const string PageNofM = "=\"Page \" & Globals!PageNumber & \" of \" & Globals!TotalPages";
    private const char PageMark = '\uE0F1', CountMark = '\uE0F2', EndMark = '\uE0F3';

    // The page-footer pass can take over a masked Page N of M, but not a bookmark
    // carrying a decoration, a formula error or any other payload after the end mark.
    internal bool IsPlainPageLabel(string bookmark) =>
        pageLabel != null && bookmark.StartsWith($"=\"{pageLabel}|\"", StringComparison.Ordinal) &&
        bookmark.EndsWith($" & \"{EndMark}\" & \"\"", StringComparison.Ordinal);

    // A page number or count that is the whole value or one part of a joined text.
    [GeneratedRegex(@"(?<=^=?|& |Replace\(CStr\()Globals!(?:TotalPages|PageNumber)(?=\)| &|$)")]
    private static partial Regex JoinedPages();

    // The mark of a cell whose whole text is one formula. That text is worked out again for the page it
    // prints on. A formula inside a text object replaces only its own part.
    internal bool ComputesText(string? tooltip)
    {
        string start = "=\"" + prefix;
        if (tooltip?.StartsWith(start, StringComparison.Ordinal) != true) return false;
        int end = tooltip.IndexOf('|', start.Length);
        return end > 0 && int.TryParse(tooltip.AsSpan(start.Length, end - start.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int id) &&
            id < placements.Count && placements[id].Scripts.Any(s => s >= 0 && scripts[s].Property == null && !textElements.ContainsKey(s) && !tabScripts.Contains(s) && !retainRenderedValues.Contains(s));
    }

    internal bool Evaluates(string stem, string name) => evaluatedFields.Contains((stem, name.TrimStart('@').ToUpperInvariant()));

    internal static PrintVariables? Mark(ReportDefinition report, ReportLayout? layout, ref string main,
        Dictionary<string, string>? children, PrintConditionalFormats.Plan? formats, List<string> warnings, IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, PrintDrilldowns? drilldowns,
        IReadOnlyDictionary<string, object?>? rangeParameters = null, IReadOnlySet<(string Stem, string Name)>? resolvedBalances = null)
    {
        var plan = MarkScripts(report, layout, ref main, children, formats, warnings, reading, drilldowns, rangeParameters, resolvedBalances);
        // The engine evaluates body text while laying out rows. TotalPages is
        // still 1 there, even in a report footer. Page bands already have the
        // final count. Mark the special fields that print it, alone or joined with other text.
        if (!main.Contains("Globals!TotalPages", StringComparison.Ordinal)) return plan;
        var doc = XDocument.Parse(main, LoadOptions.PreserveWhitespace);
        var ns = doc.Root!.Name.Namespace;
        var body = doc.Root.Element(ns + "Body");
        if (body == null) return plan;
        var labels = body.Descendants(ns + "Textbox").Where(t => t.Element(ns + "Value")?.Value is ['=', ..] value &&
            value.Contains("Globals!TotalPages", StringComparison.Ordinal) &&
            !JoinedPages().Replace(value, "").Contains("Globals!TotalPages", StringComparison.Ordinal) &&
            (t.Element(ns + "Bookmark") is not { } mark || mark.Value.StartsWith(PrintCaptionDecorations.MarkStart, StringComparison.Ordinal) ||
                formats?.MarksRecordError(mark.Value) == true)).ToArray();
        if (labels.Length == 0) return plan;
        plan ??= new PrintVariables();
        plan.pageLabel = "RptStudioPageLabel" + Guid.NewGuid().ToString("N");
        foreach (var label in labels)
        {
            string value = label.Element(ns + "Value")!.Value;
            // The marks for a decorated text are read after this one.
            string rest = label.Element(ns + "Bookmark") is { } mark ? $"({mark.Value[1..]})" : "\"\"";
            bool special = value == PageNofM && label.Element(ns + "Bookmark") == null;
            if (value == "=Globals!TotalPages")
            {
                label.SetElementValue(ns + "Bookmark", FormattableString.Invariant($"=\"{plan.pageLabel}{plan.pageCounts.Count}|{CountMark}{EndMark}\" & {rest}"));
                var style = label.Element(ns + "Style");
                plan.pageCounts.Add((style?.Element(ns + "Format")?.Value, style?.Element(ns + "Language")?.Value));
            }
            // The text with the numbers of the layout goes along, to tell a whole text from one that is cut.
            // The special field Page N of M without a decoration goes without it and always prints whole.
            else label.SetElementValue(ns + "Bookmark", $"=\"{plan.pageLabel}|\" & " + JoinedPages().Replace(value[1..],
                m => $"\"{(m.Value.EndsWith("PageNumber", StringComparison.Ordinal) ? PageMark : CountMark)}\"") + $" & \"{EndMark}\" & {(special ? "\"\"" : value[1..])} & \"{EndMark}\" & {rest}");
        }
        main = doc.ToString(SaveOptions.DisableFormatting);
        return plan;
    }

    // A formula also joins the print pass for a neighbor that another one reads or beside a separated total. It can bring
    // an input that this pass does not know, or another formula with one. The formula that fails then leaves with a
    // message, together with those that need it, and the others keep their values.
    private static PrintVariables? MarkScripts(ReportDefinition report, ReportLayout? layout, ref string main,
        Dictionary<string, string>? children, PrintConditionalFormats.Plan? formats, List<string> warnings,
        IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, PrintDrilldowns? drilldowns,
        IReadOnlyDictionary<string, object?>? rangeParameters, IReadOnlySet<(string Stem, string Name)>? resolvedBalances)
    {
        var refused = new Dictionary<(string Stem, string Name, string? Property), string>();
        while (true)
        {
            int said = warnings.Count, before = refused.Count;
            var plan = MarkScripts(report, layout, ref main, children, formats, warnings, reading, drilldowns, rangeParameters, resolvedBalances, refused);
            if (plan != null || refused.Count == before) return plan;
            warnings.RemoveRange(said, warnings.Count - said);
        }
    }

    private static bool JoinsSeparatedTotal(Formula formula) => formula.CallError == null &&
        (formula.Helpers.Any(h => PrintedTotals.FollowPrint(formula.Scope.Layout).Contains(h.Name)) ||
         formula.Check.References.Any(r => PrintedTotals.Is(formula.Scope.Layout, r.Name)));

    private static bool UsesFinalPageCount(Formula formula) => formula.Scope.Stem == "Report" &&
        formula.Check.Identifiers.Any(id => id is "totalpagecount" or "pagenofm");

    // The report engine calls the formula engine for this formula, so an amount has its currency there.
    private static bool HasCall(Formula formula) => formula.Scope.Definition.Fields.OfType<FormulaField>()
        .Any(f => f.Name.TrimStart('@').Equals(formula.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase) && PrintEngineCalls.Has(f.FormulaText));

    // An amount beside a page number or a total prints in the report engine too, only without its currency.
    private static bool JoinsForCurrency(Formula formula) => formula.CallError == null && formula.Condition == null && formula.Tab == null && ReadsCurrency(formula) &&
        formula.Check.Variables.Count == 0 && !FormulaDependencies.UsesRecord(formula.Check);

    // One of these that fails leaves the print pass on its own. A formatting formula has its stored setting then.
    private static bool JoinsAlone(Formula formula) => formula is { CallError: null, Condition.Title.Length: > 0 } ||
        JoinsSeparatedTotal(formula) || JoinsForCurrency(formula) ||
        formula.CallError == null && (UsesFinalPageCount(formula) || UsesVariableTotal(formula) || CarriesGlobal(formula.Check));

    internal static bool HasEvaluationTime(FormulaEngine.Check check) =>
        check.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords" or "whileprintingrecords");

    // A Global assignment that reads its previous value needs print order even without a directive.
    // Explicit read and print passes have their own rules for stored values and converted balances.
    private static bool CarriesGlobal(FormulaEngine.Check check, string? name = null) =>
        !HasEvaluationTime(check) &&
        check.Variables.Any(v => v.Scope == 1 && !v.Own && v.Assigned && (name == null || v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));

    // Hidden accumulators have no printed cell to run here. Keep their converted footer totals.
    private static bool HasPrintedField(Formula formula) => formula.Scope.Definition.Sections.Any(section =>
        !PrintMissingColumns.Hidden(section) && section.Objects.Any(item => !PrintMissingColumns.Hidden(item) &&
            string.Equals(ValueSource(item), "@" + formula.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase)));

    // The contribution can be checked at its own placement only when it
    // does not depend on the state of other printed calculations.
    private static bool CanCheckDivision(Formula formula, List<Formula> candidates)
    {
        // A placed input can have its own print state. A comment or a
        // field name mentioning a print function does not give it one.
        bool InputUsesPrintState(string name) => candidates.Any(f => f.Scope == formula.Scope && f.Condition == null && f.Tab == null &&
            name.Equals(f.Name, StringComparison.OrdinalIgnoreCase) && (f.CallError != null || f.Check.Variables.Count > 0 ||
                FormulaDependencies.UsesRecord(f.Check) || FormulaDependencies.UsesPage(f.Check)));
        var check = formula.Check;
        if (formula.CallError != null || formula.Helpers.Any(h => h.Check.Variables.Count != 0) ||
            check.References.Any(r => r.Summary != null || r.Name.StartsWith('#') ||
                r.Name.StartsWith('@') && InputUsesPrintState(r.Name[1..]))) return false;
        string source = "@" + formula.Name.TrimStart('@');
        var placements = formula.Scope.Definition.Sections.SelectMany(s => s.Objects
            .Where(o => source.Equals(ValueSource(o), StringComparison.OrdinalIgnoreCase)).Select(o => (s, o))).ToArray();
        return placements is [(var section, FieldObject { Format.CanGrow: false } field)] && section.Type == SectionType.Details &&
            !PrintMissingColumns.Hidden(section) && !PrintMissingColumns.Hidden(field);
    }

    private static bool UsesVariableTotal(Formula formula) => formula.Check.Variables.Count > 0 &&
        (formula.Condition == null && formula.Scope.Layout.VariableTotals.Contains(formula.Name) ||
         formula.Check.References.Any(r => r.Name.StartsWith('@') && PrintedTotals.Is(formula.Scope.Layout, r.Name)));

    // Summaries and running totals have their own evaluation passes.
    private static bool WithoutTotals(Formula f) => f.Check.References.All(r => r.Summary == null && !r.Name.StartsWith('#'));

    // The report engine has no currency, so an amount would lose its symbol there.
    private static bool ReadsCurrency(Formula f) => WithoutTotals(f) && (f.Check.Calls.Contains("ccur") || f.Check.References.Any(r => r.Name.StartsWith('@')
        ? f.Scope.Layout.Formulas.GetValueOrDefault(r.Name[1..])?.ResultKind == 2 : f.Scope.Layout.Inputs?.Types.GetValueOrDefault(r.Name.ToLowerInvariant()) == 2));

    // The name of a formula in a message. An object can have another name inside the print.
    private static string Name(Formula formula) => formula.Condition is { Title: { Length: > 0 } title } ? title[..title.IndexOf(" (", StringComparison.Ordinal)] : "@" + formula.Name;

    // Why a formula leaves the print pass on its own. The report engine no longer has one of the first three.
    private static string LeftOut(Formula formula, string reason)
    {
        if (formula.Condition is { Title: { Length: > 0 } title, Property: var property })
            return $"{title}: {(reason.StartsWith($"@{formula.Name}: ", StringComparison.Ordinal) ? reason[(formula.Name.Length + 3)..] : reason).TrimEnd('.')}.{(property is "Suppress" or "SuppressDuplicate" or "DropShadow" ? " Print preview prints without this formula." : " Print preview uses the stored setting.")}";
        if (UsesVariableTotal(formula))
            return $"@{formula.Name}: print preview cannot supply the total to this formula. {reason}";
        if (UsesFinalPageCount(formula) && JoinsSeparatedTotal(formula))
            return $"@{formula.Name}: print preview cannot use the final page count with this total. {reason}";
        if (JoinsSeparatedTotal(formula) && !PrintedTotals.HoldsCurrency(formula.Scope.Layout, formula.Name))
            return $"@{formula.Name}: print preview cannot give this formula the printed neighbor. {reason}";
        return JoinsForCurrency(formula) || PrintedTotals.HoldsCurrency(formula.Scope.Layout, formula.Name) ? $"@{formula.Name}: print preview cannot write the currency of this formula. {reason}"
            : reason.StartsWith('@') ? reason : $"@{formula.Name}: {reason}";
    }

    private static (string Stem, string Name, string? Property) Key(Formula formula) => (formula.Scope.Stem, formula.Name, formula.Condition?.Property);

    private static PrintVariables? MarkScripts(ReportDefinition report, ReportLayout? layout, ref string main,
        Dictionary<string, string>? children, PrintConditionalFormats.Plan? formats, List<string> warnings,
        IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, PrintDrilldowns? drilldowns,
        IReadOnlyDictionary<string, object?>? rangeParameters, IReadOnlySet<(string Stem, string Name)>? resolvedBalances,
        Dictionary<(string Stem, string Name, string? Property), string> refused)
    {
        if (layout == null) return null;
        var candidates = new List<Formula>();
        var keptCallers = new List<Formula>();
        string mainRdl = main;
        Collect(new("Report", report, layout));
        for (int i = 0; i < candidates.Count; i++)
            if (refused.TryGetValue(Key(candidates[i]), out var reason)) candidates[i] = candidates[i] with { CallError = reason };
            else if (candidates[i] is { CallError: null } field && field.Check.Identifiers.Contains("inrepeatedgroupheader") &&
                !field.Check.Declared.Contains("inrepeatedgroupheader", StringComparer.OrdinalIgnoreCase) &&
                !field.Check.Variables.Any(v => v.Name.Equals("inrepeatedgroupheader", StringComparison.OrdinalIgnoreCase)) &&
                !field.Scope.Layout.Functions.ContainsKey("InRepeatedGroupHeader"))
                // An unavailable header flag would abort the entire batch of print events.
                candidates[i] = field with { CallError = LeftOut(field, "Print preview cannot evaluate InRepeatedGroupHeader.") };
            else if (candidates[i] is { CallError: null, Scope.Stem: not "Report" } inChild && FormulaDependencies.UsesPage(inChild.Check))
                // The page of a subreport is not known here. This formula would stop all the others.
                candidates[i] = inChild with { CallError = LeftOut(inChild, $"@{inChild.Name}: a formula in a subreport cannot read the page here") };
        // A format formula that stays in the report runs its called formulas without print state. When they write a
        // variable that a print formula shares, that formula would print values without the writes. Report the call
        // and leave the linked formulas out. The format formula itself keeps its report result.
        candidates.AddRange(keptCallers.Where(rule => Variables(rule, assignedOnly: true).Any(variable =>
            candidates.Any(other => Variables(other).Contains(variable)))).ToArray());
        ReadTimeFormulas? ReadPass(Scope scope) => reading?.GetValueOrDefault(scope.Layout);
        var users = candidates.SelectMany(f => Variables(f).Select(variable => (variable, formula: f)))
            .ToLookup(pair => pair.variable, pair => pair.formula);
        // A converted running balance and its footer already include hidden rows.
        // A directive on that footer alone must not re-evaluate the visible rows.
        var balances = users.Where(group => group.Key.Report != null && group.Any(f => resolvedBalances?.Contains((f.Scope.Stem, f.Name)) == true &&
            f.Check.Variables.Any(v => v.Scope == 1 && v.Assigned && !v.Own && v.Name.Equals(group.Key.Name, StringComparison.OrdinalIgnoreCase))))
            .Select(g => g.Key).ToHashSet();
        // Some converted footer sums omit an opening or count groups that
        // did not print. Read the variable at the footer in those cases.
        bool NeedsPrintedFooter(IGrouping<VariableKey, Formula> group)
        {
            if (group.Key.Report == null) return false;
            if (group.Any(f => ReadPass(f.Scope)?.UsesGlobal(group.Key.Name) == true)) return true;
            // An embedded field or a format condition can change the balance
            // at its own placement, including through a called formula.
            if (group.Any(f => f.Condition != null && f.Check.Variables.Any(v => v.Scope == 1 && v.Assigned &&
                v.Name.Equals(group.Key.Name, StringComparison.OrdinalIgnoreCase)))) return true;
            if (balances.Contains(group.Key)) return false;
            var uses = group.SelectMany(f => f.Check.Variables).Where(v => v.Scope == 1 &&
                v.Name.Equals(group.Key.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (!uses.Any(v => !v.Assigned) || !uses.Any(v => v.Assigned && !v.Own)) return false;
            // A conditional writer or a reader with several uses of the variable
            // can require the print pass even when the opening is zero.
            if (PrintBalances.FiltersGroups(group.First().Scope.Definition) && group.Any(f =>
                f.Check.Variables.Any(v => v is { Scope: 1, Kind: 1 or 2, Assigned: true, Own: false } &&
                    v.Name.Equals(group.Key.Name, StringComparison.OrdinalIgnoreCase)) && HasPrintedField(f) &&
                !f.Check.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords"))) return true;
            return group.Any(f => f.Check.Variables is [{ Scope: 1, Kind: 1 or 2, Assigned: true, Own: true }] &&
                    PrintBalances.LiteralOpening(f.Source, out _) is < 0 or > 0 && f.Scope.Definition.Sections.Any(s =>
                        s.Type is SectionType.ReportHeader or SectionType.GroupHeader &&
                        s.Objects.Any(o => string.Equals(ValueSource(o), "@" + f.Name, StringComparison.OrdinalIgnoreCase))));
        }
        var printedFooters = users.Where(NeedsPrintedFooter).Select(g => g.Key).ToHashSet();
        // A footer may read the global through an unplaced formula, including
        // through another such call. Only the print pass has the call order.
        static bool CallsReader(Formula formula, string name) => formula.Helpers.Any(h => h.Check.Variables.Any(v =>
            v.Scope == 1 && !v.Assigned && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        static bool RequestsPrint(Formula f) => f.Check.Balance == null && f.Check.Identifiers.Contains("whileprintingrecords");
        var active = users.Where(group => group.Key.Report == null || printedFooters.Contains(group.Key) || group.Any(f =>
                f.Condition != null || FormulaDependencies.UsesRecord(f.Check) || f.Scope.Stem == "Report" && FormulaDependencies.UsesPage(f.Check) ||
                RequestsPrint(f) && !balances.Contains(group.Key) ||
                balances.Contains(group.Key) && CallsReader(f, group.Key.Name) ||
                CarriesGlobal(f.Check, group.Key.Name) && resolvedBalances?.Contains((f.Scope.Stem, f.Name)) != true && HasPrintedField(f)) ||
            // Two fields can reuse a name but each assign it before reading it. Only a
            // carried value needs print order, and a converted balance already has it.
            group.Any(f => UsesVariableTotal(f) && resolvedBalances?.Contains((f.Scope.Stem, f.Name)) != true &&
                !f.Check.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords")) &&
            group.Any(f => f.Check.Variables.Any(v => !v.Own && v.Scope == 1 && v.Name.Equals(group.Key.Name, StringComparison.OrdinalIgnoreCase))))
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
            f.Condition?.Property == "SuppressDuplicate" || f.Condition?.DisplayFormat != null || f.EmbeddedValue || f.Condition?.UsesPrintedField == true ||
            f.Condition == null && displayedSources.Contains((f.Scope, f.Name.ToUpperInvariant())) ||
            f.Condition == null && f.Check.Identifiers.Contains("whileprintingrecords") && duplicateSources.Contains((f.Scope, f.Name.ToUpperInvariant())) || f.Dependencies.Length > 0 || BeforeRecords(f) || NeedsBoundSelection(f) || UsesPrintRange(f) ||
            f.Condition != null && ReadPass(f.Scope)?.ReadsStoredValue(f.Check, f.Condition.Field) == true ||
            f.Tab != null && (f.Check.Variables.Count > 0 || FormulaDependencies.UsesPage(f.Check) || FormulaDependencies.UsesRecord(f.Check)) ||
            FormulaDependencies.UsesRecord(f.Check) && WithoutTotals(f) ||
            f.Condition?.PlacedTotal != null || f.Condition == null && PrintedTotals.HoldsCurrency(f.Scope.Layout, f.Name) ||
            f.Scope.Stem == "Report" && FormulaDependencies.UsesPage(f.Check) && (f.Condition != null ||
                WithoutTotals(f) && (f.Check.Identifiers.Any(id => id is "pagenofm" or "totalpagecount") ||
                    footerFields.Contains("@" + f.Name)) ||
                ReadsCurrency(f) && (f.Condition != null || !HasCall(f)) || f.Check.Identifiers.Any(id => id is "whileprintingrecords" or "for" or "while" or "do") ||
                f.Check.Calls.Any(f.Scope.Layout.Functions.ContainsKey)) ||
            f.Check.References.Any(r => r.After && ReadPass(f.Scope)?.Columns.ContainsKey(r.Name) == true)).ToArray();
        // A reader, a reset or a called formula can put the whole variable
        // in print order. Converting its sum still leaves the print pass
        // responsible for divisions in the contribution and its helpers.
        var divisionChecks = candidates.Where(f => f.Condition == null && f.Tab == null &&
            (f.Check.ZeroDivisor || f.Helpers.Any(h => h.Check.ZeroDivisor)) &&
            resolvedBalances?.Contains((f.Scope.Stem, f.Name)) == true &&
            Variables(f).Any(key => users[key].Any(RequestsPrint)) && CanCheckDivision(f, candidates)).ToHashSet();
        if (active.Count == 0 && ordered.Length == 0 && divisionChecks.Count == 0) return null;

        var plan = new PrintVariables { reading = reading, drilldowns = drilldowns, rangeParameters = rangeParameters, neighborColumns = formats?.NeighborColumns };
        int Register(Scope scope)
        {
            int index = plan.layouts.Count;
            plan.layouts.Add(scope.Layout);
            plan.subreports.Add(SubreportMessages.Prefix(report, scope.Definition));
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
                plan.marking = formula;
                foreach (string name in formula.Dependencies)
                {
                    var matches = byName[(formula.Scope, name.ToUpperInvariant())].ToArray();
                    if (matches.Length != 1 && formula.CallError != null) continue;
                    if (matches.Length != 1) throw new NotSupportedException($"@{formula.Name}: EvaluateAfter needs a placed formula named @{name} in this report.");
                    pending.Enqueue(matches[0]);
                }
            }
            // A formula already in the print pass still supplies its normal value.
            divisionChecks.ExceptWith(participants);
            participants.UnionWith(divisionChecks);
            // A field whose called formulas cannot run leaves print preview together with the formulas that
            // share its variables, evaluation order or printed value. The rest of the report keeps its values.
            var blocked = participants.Where(f => f.CallError != null).ToList();
            foreach (var formula in blocked) warnings.Add("Print variables: " + formula.CallError);
            var alone = new List<string>();
            for (int i = 0; i < blocked.Count; i++)
                foreach (var other in participants.Where(other => !blocked.Contains(other) && Needs(other, blocked[i])).ToArray())
                {
                    blocked.Add(other);
                    if (JoinsAlone(other)) warnings.Add("Print variables: " + LeftOut(other, $"It needs {Name(blocked[i])}."));
                    // A stored setting of an object is no formula of the report.
                    else if (other.Condition == null || other.EmbeddedValue) alone.Add(Name(other));
                }
            if (alone.Count > 0) warnings.Add($"Print variables: These formulas can print another value, because they need one of the formulas above: {string.Join(", ", alone.Distinct())}.");
            participants.ExceptWith(blocked);
            if (participants.Count == 0) return null;
            var pageDependent = PageDependentLayoutRules(candidates, users);
            foreach (var group in candidates.Where(participants.Contains).GroupBy(f => f.Scope))
            {
                var scope = group.Key;
                var doc = XDocument.Parse(scope.Stem == "Report" ? main : children![scope.Stem], LoadOptions.PreserveWhitespace);
                int index = scope.Stem == "Report" && plan.mainScope >= 0 ? plan.mainScope : Register(scope);
                if (scope.Stem == "Report") plan.mainScope = index;
                plan.MarkCells(doc, group, index, formats?.Cells.GetValueOrDefault(scope.Stem) ?? [], pageDependent, printedFooters, divisionChecks, warnings);
                plan.RemoveConvertedPrintClocks(doc, group);
                foreach (var field in group.Where(f => f.Condition == null || f.EmbeddedValue))
                    plan.evaluatedFields.Add((scope.Stem, field.Name.TrimStart('@').ToUpperInvariant()));
                changed.Add(scope.Stem, doc.ToString(SaveOptions.DisableFormatting));
            }
            plan.marking = null;
            plan.BindPrerequisites();
        }
        catch (NotSupportedException ex)
        {
            // Without a formula that can leave on its own, one that fails stops this pass, and the report engine prints the values.
            var joined = candidates.Where(JoinsAlone).ToArray();
            if (plan.marking is { } failed)
            {
                if (joined.Length > 0 || refused.Count > 0) refused.TryAdd(Key(failed), LeftOut(failed, ex.Message));
            }
            else foreach (var formula in joined.Where(f => JoinsSeparatedTotal(f) || JoinsForCurrency(f))) refused.TryAdd(Key(formula), LeftOut(formula, ex.Message));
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
            // A suppressed picture has no image here, nor has one outside the fixed frame of its subreport.
            string rdl = scope.Stem == "Report" ? mainRdl : children!.GetValueOrDefault(scope.Stem) ?? "";
            bool HasImage(string name, string element = "Image") => rdl.Contains($"<{element} Name=\"{name}\"", StringComparison.Ordinal);
            var missing = scope.Definition.Sections.SelectMany((s, section) => s.Objects.OfType<ImageObject>()
                .Where(p => !HasImage(formats?.PictureName(p) ?? RdlConverter.SubreportRdlName("", p.Name))).Select(p => (section, p.Name, p.Bounds))).ToHashSet();
            var sites = (formats?.Cells.GetValueOrDefault(scope.Stem) ?? []).Concat((formats?.Images.GetValueOrDefault(scope.Stem) ?? []).Where(image => HasImage(image.Name, image.Element))).ToArray();
            bool hasOrder = scope.Layout.Formulas.Values.Any(f => f.Text.Contains("evaluateafter", StringComparison.OrdinalIgnoreCase) ||
                f.Text.Contains("beforereadingrecords", StringComparison.OrdinalIgnoreCase)) ||
                sites.SelectMany(s => s.Rules).Any(rule => rule.Check.References.Any(r => r.After));
            var formulaCalls = new PrintFormulaCalls(scope.Layout, fields, ReadPass(scope)?.Columns,
                scope.Stem == "Report" ? drilldowns?.TabFields : null);
            // A field is also a candidate when it names a called formula that may use print state, directly or through
            // the formulas that one names. Bare {@HiddenUpdate} and {@Bridge} -> {@HiddenUpdate} both write in SP40.
            var callable = scope.Layout.Formulas.Where(f => formulaCalls.CanCall(f.Key)).ToArray();
            var stateful = callable.Where(f => FormulaDependencies.MayUsePrintState(f.Value.Text)).Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            while (callable.FirstOrDefault(f => !stateful.Contains(f.Key) && NamesStateful(f.Value.Text)).Key is { } more) stateful.Add(more);
            bool NamesStateful(string text) => stateful.Any(name => text.Contains("{@" + name + "}", StringComparison.OrdinalIgnoreCase));
            bool Candidate(string text) => hasOrder || FormulaDependencies.MayUsePrintState(text) || NamesStateful(text);
            var formulas = scope.Layout.Formulas.Where(f => fields.Contains("@" + f.Key.TrimStart('@')) && (Candidate(f.Value.Text) || PrintedTotals.HoldsCurrency(scope.Layout, f.Key))).ToArray();
            var checks = FormulaEngine.CheckFormulas(formulas.Select(f => f.Value).ToArray(), functions: scope.Layout.Functions);
            var tabs = scope.Stem == "Report" && drilldowns != null ? drilldowns.TabFields.Where(t =>
                scope.Layout.Formulas.TryGetValue(t.Field.TrimStart('@'), out var source) && Candidate(source.Text)).ToArray() : [];
            var tabSources = tabs.Select(t => scope.Layout.Formulas[t.Field.TrimStart('@')]).ToArray();
            var tabChecks = FormulaEngine.CheckFormulas(tabSources, functions: scope.Layout.Functions);
            // The format formulas that print preview leaves to the report. Only one that names a formula can call one.
            // One that hides or links a picture without an image does not run, so what it writes is missing too.
            var kept = new List<(string Name, ReportFormula Source, bool Unprinted)>();
            foreach (var (section, obj) in scope.Layout.Sections.SelectMany(s => s.Objects, (s, o) => (s.FileIndex, o)))
            {
                var rules = (obj.StoredFormatRules ?? []).Select(rule => (rule.Property, Source: rule.Expression));
                if (obj.StoredSuppression is { } suppression) rules = rules.Append(("Suppress", suppression));
                foreach (var (property, source) in rules)
                {
                    bool unprinted = property is "Suppress" or "Hyperlink" && missing.Contains((section, obj.Name, obj.Bounds));
                    if (unprinted || source.Text.Contains("{@", StringComparison.Ordinal) && !kept.Exists(rule => !rule.Unprinted && rule.Name == obj.Name + "." + property) &&
                        !sites.Any(site => site.Rules.Any(rule => rule.Property == property && rule.Object.Name == obj.Name && rule.Object.Bounds == obj.Bounds)))
                        kept.Add((obj.Name + "." + property, source, unprinted));
                }
            }
            var keptChecks = FormulaEngine.CheckFormulas(kept.Select(rule => rule.Source).ToArray(), functions: scope.Layout.Functions);
            var called = formulaCalls.ForPrinting(checks.Concat(tabChecks).Concat(sites.SelectMany(s => s.Rules).Select(r => r.Check)).Concat(keptChecks));
            for (int i = 0; i < kept.Count; i++)
            {
                var caller = Calling(new(scope, kept[i].Name, kept[i].Source, keptChecks[i]), called);
                // It only stops the formulas that wait for a variable that it sets.
                if (kept[i].Unprinted) caller = caller with { Check = caller.Check with { References = [], Variables = [.. caller.Check.Variables.Where(v => v.Assigned)] } };
                if (caller.Callees is [var callee, ..])
                    keptCallers.Add(caller with { CallError = caller.CallError ??
                        $"@{caller.Name}: a format formula or drilldown caption cannot call @{callee} in print preview." });
                else if (kept[i].Unprinted)
                    keptCallers.Add(caller with { CallError = $"@{caller.Name}: the formula of a picture that is not printed cannot set a variable in print preview." });
            }
            for (int i = 0; i < formulas.Length; i++) candidates.Add(Calling(new(scope, formulas[i].Key, formulas[i].Value, checks[i]), called));
            for (int i = 0; i < tabs.Length; i++)
                candidates.Add(Calling(new(scope, tabs[i].Field.TrimStart('@'), tabSources[i], tabChecks[i], Tab: tabs[i]), called));
            foreach (var site in sites)
                foreach (var rule in site.Rules)
                {
                    string owner = rule.TextElement is { } element ? FormattableString.Invariant($"{site.Name}[{element.Element.Index}]") : site.Name;
                    string name = rule.Property == PrintTextElements.PrintedValue ? rule.TextElement!.PrintedName! : owner + "." + rule.Property;
                    var candidate = Calling(new(scope, name, rule.Source, rule.Check, site, rule), called);
                    if (candidate.CallError == null && PrintDisplayFormats.IsDisplayRule(rule.Property, rule.DisplayFormat))
                    {
                        if (PrintDisplayFormats.UnsupportedPhase(candidate.Check, isCondition: true) is { } unsupported)
                            candidate = candidate with { CallError = $"@{name}: {unsupported}" };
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

        // The caller takes the variables, identifiers, functions and inputs of every formula it calls, so it joins
        // their print order and binds their database fields. The calls themselves become earlier print events.
        Formula Calling(Formula caller, PrintFormulaCalls.Plan called)
        {
            if (called.Resolve(caller.Check) is not { } calls) return caller;
            string? error = calls.Error;
            if (caller.Condition is { Property: not ("Suppress" or PrintTextElements.PrintedValue) } || caller.Tab != null)
                error = $"a format formula or drilldown caption cannot call @{calls.Direct[0]} in print preview.";
            else if (BeforeRecords(caller))
                error = $"a BeforeReadingRecords formula cannot call @{calls.Direct[0]} in print preview.";
            return caller with
            {
                Check = calls.Check,
                Helpers = calls.Ordered,
                Callees = calls.Direct,
                OwnCheck = caller.Check,
                CallError = error == null ? null : $"@{caller.Name}: {error}"
            };
        }
    }

    // Whether the field that a condition formats holds an amount.
    private static bool IsCurrency(Formula formula) => formula.Condition is { } rule && (rule.PlacedTotal == "Currency" || rule.PlacedTotal == null && rule.Field is { Length: > 1 } field &&
        (field[0] == '@' ? formula.Scope.Layout.Formulas.GetValueOrDefault(field[1..])?.ResultKind : formula.Scope.Layout.Inputs?.Types.GetValueOrDefault(field.ToLowerInvariant())) == 2);

    private static bool UsesPrintClock(FormulaEngine.Check check, ReportFormula source, ReportLayout layout) =>
        check.Identifiers.Contains("whileprintingrecords") && PrintScripts.UsesReportClock(source, layout);

    // The converter compiles all calculated columns, including those whose text the print
    // interpreter supplies. Its fallback for a saved clock reads today's date or emits an
    // invalid RDL expression. A WhilePrintingRecords value cannot be read by record selection.
    private void RemoveConvertedPrintClocks(XDocument doc, IEnumerable<Formula> formulas)
    {
        var names = formulas.Where(f => (f.Condition == null || f.EmbeddedValue) && f.Tab == null)
            .SelectMany(f => f.Helpers.Select(h => (h.Name, h.Source, h.Check, f.Scope.Layout)).Append((f.Name, f.Source, f.Check, f.Scope.Layout))
                .Where(h => UsesPrintClock(h.Check, h.Source, h.Layout))
                .Select(h => FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = PrintFieldNames.Text(f.Scope.Definition, "{@" + h.Name + "}") })))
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

    // Whether a formula has another value when the missing one does not run: that one sets a variable of it, comes before
    // it, or has a part in the same printed value. Basic syntax can give an array its size where it declares it, and an
    // array without a size stops its readers.
    private static bool Needs(Formula formula, Formula missing) => Variables(missing, assignedOnly: true, sized: missing.Source.Basic).Intersect(Variables(formula)).Any() ||
        formula.Scope == missing.Scope && (Uses(formula, missing) || SameDisplayFormat(formula, missing));

    private static bool SameDisplayFormat(Formula a, Formula b) =>
        a.Cell != null && ReferenceEquals(a.Cell, b.Cell) &&
        a.Condition != null && b.Condition != null &&
        PrintDisplayFormats.SameFamily(a.Condition.Property, b.Condition.Property);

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

        var pending = new Queue<Formula>(candidates.Where(f => FormulaDependencies.UsesPage(f.Check) || !BeforeRecords(f) && InPageBand(f)));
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
        IReadOnlyList<PrintConditionalFormats.ConditionalCell> sites, HashSet<Formula> pageDependent, HashSet<VariableKey> printedFooters,
        HashSet<Formula> divisionChecks, List<string> warnings)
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
            marking = formula;
            string name = formula.Name;
            bool independent = formula.Condition == null && formula.Tab == null && (FormulaDependencies.UsesRecord(formula.Check) ||
                UsesFinalPageCount(formula) || NeedsBoundSelection(formula) || formula.Check.Identifiers.Contains("whileprintingrecords")) &&
                (formula.Check.Variables.Count == 0 || UsesFinalPageCount(formula) && formula.Check.Variables.All(v => v.Scope == 2)) &&
                formula.Dependencies.Length == 0;
            bool repeated = formula.Condition == null && formula.Tab == null && repeatedNames.Contains(name);
            var matches = formula.Tab is { } tab ? cells.Where(b => (string?)b.Attribute("Name") == tab.Cell) : formula.Cell != null
                ? doc.Descendants(ns + formula.Cell.Element).Where(b => (string?)b.Attribute("Name") == formula.Cell.Name)
                : ValueCells();
            var positions = matches.ToArray();
            // A statically hidden report header can be absent from the layout.
            // Its page-count display must not disable calculations elsewhere.
            if (positions.Length == 0 && independent && UsesFinalPageCount(formula) && !HasPrintedField(formula)) continue;
            if (positions.Length == 0 && formula.Condition == null && formula.Tab == null &&
                formula.Check.Variables.Count > 0 && formula.Check.Variables.All(v => v.Scope == 1 && !v.Assigned))
            {
                // Group selection can replace Sum with a lookup of the original
                // group total. Match that footer by its placed field as well.
                bool readVariable = Variables(formula).Any(printedFooters.Contains);
                bool filtered = readVariable && PrintBalances.FiltersGroups(definition);
                var names = definition.Sections.Where(s => s.Type is SectionType.GroupFooter or SectionType.ReportFooter)
                    .SelectMany(s => s.Objects.OfType<FieldObject>()).Where(o => o.FieldName.Equals("@" + name, StringComparison.OrdinalIgnoreCase))
                    .Select(o => PrintBandPlaces.PrintName(definition, o.Name, o.Bounds)).ToArray();
                var totals = cells.Where(b => names.Contains((string?)b.Attribute("Name")) &&
                    b.Element(ns + "Value") is { } total && (filtered || PrintTopN.Calls(total.Value).Any())).ToArray();
                if (totals.Length > 0 && totals.Length == names.Length)
                {
                    if (!readVariable) continue;
                    positions = totals;
                }
            }
            if (positions is [var growing] && ApplyGrowingFormat(formula, growing)) continue;
            if (positions.Length == 0 || !independent && !repeated && positions.Length != 1 ||
                positions.Any(cell => cell.Element(ns + "ToolTip") != null || !independent && formula.Condition?.TextElement == null && formula.Condition?.Property != "SuppressDuplicate" && formula.Condition?.DisplayFormat == null &&
                    !(formula.Condition?.Property == "Suppress" && formula.Cell?.Rules.Any(r => PrintDisplayFormats.PropertyKind(r.Property) == PrintDisplayKind.Number) == true) &&
                    cell.Element(ns + "CanGrow")?.Value == "true" && !PrintObjectFlow.Measures(cell)))
            {
                // A converted sum still has its value without this check.
                if (divisionChecks.Contains(formula)) continue;
                throw new NotSupportedException($"@{name}: print preview needs one fixed-size field or text object at this placement.");
            }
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
                var value = FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = PrintFieldNames.Text(formula.Scope.Definition, "{" + source + "}") });
                // In page bands the converter can inline the calculated dataset field into the textbox.
                // Match both the placed object's name and its calculated expression.
                var computed = fields.FirstOrDefault(f => value.Equals("=Fields!" + (string?)f.Attribute("Name") + ".Value",
                    StringComparison.OrdinalIgnoreCase))?.Element(ns + "Value")?.Value;
                var inlined = computed?.StartsWith('=') == true ? "=(" + computed[1..] + ")" : null;
                var names = placements.Where(o => o.Name.Length > 0).Select(o => RdlConverter.SubreportRdlName("", o.Name)).ToHashSet();
                // A list ending in Chr(10) is displayed without the last break. The
                // converter wraps the field in IIf(Right(...)) at that placement.
                string? trimmed = value.StartsWith("=Fields!", StringComparison.Ordinal) && formula.Check.Variables.Count > 0
                    ? "=IIf(Right(" + value[1..] + ", " : null;
                return cells.Where(b => string.Equals(b.Element(ns + "Value")?.Value, value, StringComparison.OrdinalIgnoreCase) ||
                    trimmed != null && b.Element(ns + "Value")?.Value.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase) == true ||
                    inlined != null && names.Contains((string?)b.Attribute("Name") ?? "") && b.Element(ns + "Value")?.Value == inlined ||
                    sites.Any(site => site.Name == (string?)b.Attribute("Name") && string.Equals(site.OriginalValue, value, StringComparison.OrdinalIgnoreCase)));
            }
        }

        int PlacedSection(Formula formula) => formula.Condition?.Section ?? formula.Tab?.Section ??
            formula.Scope.Definition.Sections.FindIndex(section => section.Objects.Any(obj =>
                string.Equals(ValueSource(obj), "@" + formula.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase)));

        // A balance that still needs print events cannot see a missing Details
        // row. Include the count on its readers too, in case no detail prints.
        var read = formulas.SelectMany(f => f.Check.Variables).Where(v => v.Scope == 1 && !v.Assigned)
            .Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var writers = formulas.Where(f => !divisionChecks.Contains(f) && (f.Condition == null || f.EmbeddedValue) && f.Check.Variables.Any(v =>
                v is { Scope: 1, Kind: 1 or 2, Assigned: true, Own: false } &&
                (read.Contains(v.Name) || f.Check.ResultKind is 1 or 2 || f.Check.Balance != null)) &&
            definition.Sections.ElementAtOrDefault(PlacedSection(f)) is { Type: SectionType.Details } detail &&
            (detail.SuppressFormula != null || detail.Objects.Any(o => o.SuppressFormula != null) ||
             f.Scope.Layout.Sections.Any(s => s.FileIndex == PlacedSection(f) &&
                (s.StoredFormatRules?.Any(r => r.Property == "SectionSuppress") == true ||
                 s.Objects.Any(o => o.StoredSuppression != null))))).ToHashSet();
        var tracked = writers.SelectMany(f => Variables(f, assignedOnly: true)).ToHashSet();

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
                f.Check.Error == null && f.Dependencies.Length == 0 && !FormulaDependencies.UsesRecord(f.Check) && !NeedsBoundSelection(f) &&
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
            {
                marking = early.First(f => f.Check.References.Any(r => r.Name.Equals(parameter, StringComparison.OrdinalIgnoreCase)));
                bindings.Add(parameter, BindInput(sources[0].Scope, fields, ns, doc, parameter));
            }
            var ordered = sources.OrderBy(f => f.Tab != null).ThenBy(f => f.Condition != null && !f.EmbeddedValue).ToArray();
            var ids = new List<int>();
            foreach (var formula in ordered)
            {
                marking = formula;
                if (PrintDisplayFormats.UnsupportedPhase(formula.Check, formula.Condition != null) is { } phaseError)
                    throw new NotSupportedException($"@{formula.Name}: {phaseError}");
                bool before = BeforeRecords(formula);
                if (before && (formula.Check.Groups.Count != 0 || formula.Check.References.Any(r => !r.Name.StartsWith('?') && !r.Name.StartsWith('@')) ||
                    formula.Check.Identifiers.Any(id => id == "currentfieldvalue" || FormulaDependencies.IsRecordIdentifier(id) ||
                        FormulaDependencies.RequiresPrintPass(id))))
                    throw new NotSupportedException($"@{formula.Name}: BeforeReadingRecords needs a value available before the first record.");
                string? current = formula.Condition?.ReadsPrintedFormula == true || formula.Check.Identifiers.Contains("currentfieldvalue", StringComparer.OrdinalIgnoreCase)
                    ? formula.Condition?.Field : null;
                if (formula.Condition?.DisplayFormat is { } displayTarget)
                {
                    if (PrintDisplayFormats.IsFormatProperty(formula.Condition.Property))
                        displayFormats.Add(scripts.Count, displayTarget);
                    if (ordered[0].Condition != null && formula.Cell?.OriginalValue is { Length: > 1 } expression && expression[0] == '=')
                    {
                        // This is the value at this physical placement. A grouped summary can differ from its detail field.
                        var (key, rdlType) = PrintDisplayFormats.PlacedValueBinding(displayTarget.Kind);
                        bindings.TryAdd(key, new(key, expression[1..], rdlType));
                        if (current != null) current = key;
                        if (current != null && displayTarget.Kind == PrintDisplayKind.Number && IsCurrency(formula))
                            bindings.TryAdd(current = PlacedAmount, new(PlacedAmount, expression[1..], "Currency"));
                    }
                }
                else if (formula.Condition?.PlacedTotal is { } totalType && current != null && formula.Cell?.OriginalValue is ['=', .. var printed])
                    bindings.TryAdd(current = PlacedTotal, new(PlacedTotal, printed, totalType));
                if (formula.Check.Identifiers.Contains("groupnumber") && !bindings.ContainsKey(PrintGroupNumbers.Input))
                    bindings.Add(PrintGroupNumbers.Input, new(PrintGroupNumbers.Input, PrintGroupNumbers.At(cell), "Int32", "1:0"));
                foreach (var group in formula.Check.Groups)
                {
                    if (bindings.ContainsKey(group.Input)) continue;
                    var table = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1")
                        ?? throw new NotSupportedException($"GroupName needs a report grouped on {{{group.Name}}}.");
                    bindings.Add(group.Input, new(group.Input, PrintGroupNames.Expression(group, formula.Scope.Definition, table), "String", "0:"));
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
                bool inPageBand = cell.Ancestors(ns + "PageHeader").Any() || cell.Ancestors(ns + "PageFooter").Any();
                var summaryNames = formula.Check.References.Where(r => r.Summary != null)
                    .Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
                    if (!bindings.ContainsKey(name))
                    {
                        if (before && name.StartsWith('@'))
                            throw new NotSupportedException($"@{formula.Name}: BeforeReadingRecords needs a value available before the first record.");
                        if (inPageBand && name.StartsWith('@') && PrintedTotals.Is(formula.Scope.Layout, name))
                            throw new NotSupportedException("A page header or footer cannot read a calculated total here.");
                        bindings.Add(name, BindInput(formula.Scope, fields, ns, doc, name,
                            allowCalculated: !before && !inPageBand && !summaryNames.Contains(name),
                            callerName: formula.Condition == null ? formula.Name : null));
                    }
                var scriptSource = formula.Source;
                if (divisionChecks.Contains(formula))
                {
                    // Check only the addition. A display such as 100 / n
                    // needs the rendered balance with openings and hidden rows.
                    if (formula.Check.Balance is { } balance)
                        scriptSource = scriptSource with { Text = balance.Source, ResultKind = balance.Currency ? 2 : 1 };
                    retainRenderedValues.Add(scripts.Count);
                }
                if (pageDependent.Contains(formula) && PrintObjectFlow.Measures(cell))
                {
                    retainRenderedValues.Add(scripts.Count);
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
                scripts.Add(new(formula.Name, scriptSource, scope, formula.EmbeddedValue ? null : formula.Condition?.Property, current, earlier.Length == 0 ? null : earlier, before,
                    NeedsPage: formula.Scope.Stem == "Report" && FormulaDependencies.UsesPage(formula.Check), NeedsRecord: FormulaDependencies.UsesRecord(formula.Check)));
            }
            var first = ordered[0];
            // One script per called formula and report scope. Each print position gives it its own event.
            HelperScript CallScript(PrintFormulaCalls.Helper helper)
            {
                if (!helperScripts.TryGetValue((scope, helper.Name.ToUpperInvariant()), out int script))
                {
                    helperScripts.Add((scope, helper.Name.ToUpperInvariant()), script = scripts.Count);
                    scripts.Add(new(helper.Name, helper.Source, scope, NeedsPage: first.Scope.Stem == "Report" && FormulaDependencies.UsesPage(helper.Check),
                        NeedsRecord: FormulaDependencies.UsesRecord(helper.Check)));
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
            bool oneSymbolPerPage = ordered.Any(f => f.Condition is { } rule &&
                PrintDisplayFormats.UsesOneSymbolPerPage(rule.DisplayFormat, rule.Property));
            bool childInstance = first.Scope.Stem != "Report" && (oneSymbolPerPage || duplicate != null || readingScopes.ContainsKey(scope) || orderedScope || early.Length > 0 ||
                calls.Count > 0 || calledField || ordered.Any(f => f.Check.Variables.Any(v => v.Scope == 1)));
            bool repeatedValue = repeatedCells.TryGetValue((string?)cell.Attribute("Name") ?? "", out var repeatedField) &&
                first.Condition == null && first.Tab == null && repeatedField.Name.Equals(first.Name, StringComparison.OrdinalIgnoreCase);
            int band = repeatedValue ? repeatedField!.Section : PlacedSection(first);
            int section = repeatedValue || orderedScope ? band : -1;
            int sectionRow = headerReaders.Count == 0 ? -1 : Array.FindIndex(sectionRows, bandRow => cell.Ancestors(ns + "TableRow").Contains(bandRow));
            var after = ordered.SelectMany(f => f.Dependencies.Where(name => f.Condition == null || first.Condition != null ||
                !name.Equals(first.Name, StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            bool track = tracked.Count > 0 && ordered.Any(f => Variables(f).Any(tracked.Contains));
            if (track) detailBalances.Add(id, ordered.FirstOrDefault(writers.Contains)?.Name);
            bool needsRecord = track || ids.Any(i => scripts[i].NeedsRecord);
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
            string? breakAfter = hiddenRecords ? PrintBreakExpressions.AfterRecord(cell, ns) : null;
            string? groupBreakStart = hiddenRecords ? PrintBreakExpressions.BeforeGroupRow(cell, ns) : null;
            var mainBand = scope == mainScope ? definition.Sections.ElementAtOrDefault(band)?.Type : null;
            bool hasRowNumber = orderedScope || needsRecord || sectionRow >= 0 || headerReaders.Contains(cell) || calls.Count > 0 || calledField || nativeOrder >= 0 ||
                hiddenRecords;
            placements.Add(new(ids.ToArray(), inputs, childInstance, orderedScope, needsRecord, section, after)
            {
                Band = band,
                EmptyFillHeight = mainBand.HasValue ? EmptyFillHeight(cell, definition.Sections[band], ordered) : null,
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
            // A pure Shared reader in the main detail still has a value
            // when no parent rows survive selection (SP40 AccSub).
            bool sharedRead = mainBand == SectionType.Details && definition.Groups.Count == 0 && repeatedValue && ordered.All(Pure) &&
                first.Check.Variables.Any(v => v.Scope == 0);
            // A page-only condition can also hide the native counter in the empty copy.
            bool emptySection = embeddedValue != null || (needsRecord || cellSite?.RecordNumber == true ||
                sectionRow >= 0 || headerReaders.Contains(cell) || sharedRead) &&
                inputs.All(input => input.Name.StartsWith('?') || input.EmptyRecord != null);
            cell.Add(new XElement(ns + "ToolTip", Tag(false)));
            // On overflow the table may evaluate the page footer with the row
            // that moved to the next page. For a simple numeric footer, carry
            // its input on an existing detail cell with the same expression.
            // A generated page break adds a row without adding a detail section.
            if (first.Scope.Stem == "Report" && definition.Groups.Count == 0 && definition.DetailColumns == null &&
                definition.Sections.ElementAtOrDefault(band)?.Type == SectionType.PageFooter &&
                inputs is [{ Name: PrintDisplayFormats.PlacedNumber }] && !hasRowNumber && ordered.All(f => f.Condition?.Static == true) &&
                sectionRows.Where(r => !PrintBreakExpressions.IsBreakRow(r, ns)).ToArray() is [var detailRow] &&
                detailRow.Element(ns + "Visibility") == null &&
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
                if (hiddenRecords)
                {
                    expression += empty || breakAfter == null ? " & \"0|\"" : $" & IIf({breakAfter}, \"1|\", \"0|\")";
                    expression += empty || groupBreakStart == null ? " & \"0|\"" : $" & CStr({groupBreakStart}) & \"|\"";
                }
                if (needsRecord) expression += empty ? " & \"0|\"" : $" & CStr({RecordCount(cell)}) & \"|\"";
                foreach (var input in inputs)
                {
                    if (input.Constant != null) continue;
                    if (empty && (input.EmptyRecord != null || embeddedValue != null && !input.Name.StartsWith('?')))
                    {
                        expression += $" & \"{input.EmptyRecord ?? "-1:"}\"";
                        continue;
                    }
                    string expr = input.Expression;
                    string value = input.Type switch
                    {
                        "Date" => $"Format({expr}, \"yyyy-MM-dd\")",
                        "DateTime" => $"Format({expr}, \"yyyy-MM-ddTHH':'mm':'ss\")",
                        "Time" => $"Format({expr}, \"HH':'mm':'ss\")",
                        _ => $"CStr({expr})"
                    };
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
            string breakExpr = PrintBreakExpressions.AfterSectionRow(row, ns);
            string mark = $"{prefix}band|{scope.ToString(CultureInfo.InvariantCulture)}|{i.ToString(CultureInfo.InvariantCulture)}|";
            string tagExpr = $"\"{mark}\" & {markInstance} & \"|\" & CStr(RowNumber(Nothing)) & \"|\" & {breakExpr} & \"|\"";
            string tag = "=" + tagExpr;
            var rowItems = row.Descendants().Where(e => e.Name == ns + "Textbox" || e.Name == ns + "Rectangle" ||
                         e.Name == ns + "Line" || e.Name == ns + "Image")
                .Where(item => item.Ancestors(ns + "TableRow").First() == row && (string?)item.Attribute("Name") != null)
                .ToArray();
            bool taggedAlwaysVisible = false;
            foreach (var item in rowItems)
            {
                string name = (string)item.Attribute("Name")!;
                if (item.Element(ns + "ToolTip") == null)
                {
                    item.Add(new XElement(ns + "ToolTip", tag));
                    if (item.Element(ns + "Visibility") == null) taggedAlwaysVisible = true;
                }
                // On an empty dataset the converter prints its copied group and detail rows once.
                foreach (var empty in emptyItems[name + "_NoRows"])
                    if (empty.Element(ns + "ToolTip") == null)
                        empty.Add(new XElement(ns + "ToolTip", mark + "0|1|0|"));
            }
            if (!taggedAlwaysVisible && rowItems.Length > 0)
            {
                var fallback = rowItems.FirstOrDefault(r => r.Element(ns + "Visibility") == null && r.Element(ns + "ToolTip") != null)
                    ?? rowItems.FirstOrDefault(r => r.Element(ns + "ToolTip") != null);
                if (fallback != null) PrintItemMarks.Append(fallback, tagExpr);
            }
        }

        bool ApplyGrowingFormat(Formula formula, XElement box)
        {
            if (box.Name != ns + "Textbox" || formula.Condition is not { } rule ||
                formula.Check is not { Error: null, RecordLayout: { } layout }) return false;
            if (rule.Property == "Suppress" && formula.Cell?.Rules.Any(r => PrintDisplayFormats.IsFormatProperty(r.Property)) == true) return false;
            if (box.Element(ns + "CanGrow")?.Value != "true") return rule.Property == "KeepTogether";
            if (!(rule.Property is "Suppress" or "CanGrow" or "KeepTogether" && layout.Numbers == null ||
                rule.Property == "FontSize" && layout.Numbers is [>= 1 and <= 255, >= 1 and <= 255])) return false;

            var inputs = new List<object> { "RowNumber(Nothing)", "(RowNumber(Nothing) = 1)", $"(RowNumber(Nothing) = {RecordCount(box)})" };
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

        // The rows of a table count without the records that a top or bottom N leaves out.
        string RecordCount(XElement cell) => cell.Ancestors(ns + "Table").FirstOrDefault(t => t.Element(ns + "Filters") != null) is { } table
            ? $"CountRows(\"{(string?)table.Attribute("Name")}\")" : "CountRows(\"DataSet1\")";

        Input AdjacentInput(Scope report, XElement cell, FormulaEngine.AdjacentField neighbor)
        {
            var input = BindInput(report, fields, ns, doc, neighbor.Name, allowCalculated: true, neighbor: true);
            string table = (string?)cell.Ancestors(ns + "Table").FirstOrDefault()?.Attribute("Name") ?? "DataSet1";
            string direction = neighbor.Operation.StartsWith("Previous", StringComparison.Ordinal) ? "Previous" : "Next";
            string expression = neighborColumns?.Contains(neighbor.Name) == true ? input.Expression : $"{direction}({input.Expression}, \"{table}\")";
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

    private Input BindInput(Scope scope, XElement[] fields, XNamespace ns, XDocument doc, string name, bool allowCalculated = false, string? callerName = null, bool neighbor = false)
    {
        var input = BindUntyped(scope, fields, ns, doc, name, allowCalculated, callerName, neighbor);
        // The report engine holds a time as a date and time. The formula engine compares it with a time alone.
        return input.Type == "DateTime" && scope.Layout.Inputs?.Types.GetValueOrDefault(name) == TimeValues.Kind ? input with { Type = "Time" } : input;
    }

    private Input BindUntyped(Scope scope, XElement[] fields, XNamespace ns, XDocument doc, string name, bool allowCalculated, string? callerName, bool neighbor)
    {
        if (name.StartsWith('?'))
        {
            var parameter = scope.Definition.Fields.OfType<ParameterField>().FirstOrDefault(p => p.Name.TrimStart('?').Equals(name[1..], StringComparison.OrdinalIgnoreCase));
            if (scope.Stem == "Report" && rangeParameters?.TryGetValue(name[1..], out var range) == true)
                return new(name, "", "", Constant: Bound(range));
            var rdlName = parameter == null ? null : RdlConverter.ParameterRdlName(parameter);
            var xml = doc.Descendants(ns + "ReportParameter").FirstOrDefault(e => (string?)e.Attribute("Name") == rdlName);
            if (xml == null || xml.Element(ns + "MultiValue")?.Value == "true") throw new NotSupportedException($"Cannot read the scalar parameter {name}.");
            return new(name, "Parameters!" + rdlName + ".Value", Typed(xml.Element(ns + "DataType")?.Value ?? "String"));
        }
        var readColumns = reading?.GetValueOrDefault(scope.Layout)?.Columns;
        string fieldName = readColumns?.TryGetValue(name, out var column) == true ? column : name;
        if (allowCalculated && fieldName.StartsWith('@'))
            return BindCalculatedInput(scope, fields, ns, doc, name, fieldName[1..], readColumns, callerName, neighbor);
        bool bare = !fieldName.Contains('.');
        var matches = fields.Where(e => e.Element(ns + "DataField") is { } data &&
            (data.Value.Equals(fieldName, StringComparison.OrdinalIgnoreCase) || bare &&
             data.Value.Split('.')[^1].Equals(fieldName, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (!bare && matches.Length == 0 && PlacedFieldBindings.PhysicalField(scope.Definition, fieldName) is { } saved)
        {
            string physical = saved.TableName + "." + saved.ColumnName;
            matches = fields.Where(e => string.Equals(e.Element(ns + "DataField")?.Value, physical, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        if (matches.Length != 1 || Ambiguous(scope.Definition, fieldName))
            throw new NotSupportedException($"Cannot resolve {name} to one database field in this report.");
        var field = matches[0];
        return new(name, "Fields!" + (string?)field.Attribute("Name") + ".Value", Typed(field.Element(ns + "TypeName")?.Value ?? "String"));

        // The report engine has numbers only. The formula engine gives an amount its symbol.
        string Typed(string type) => type is not ("String" or "Boolean" or "DateTime") && scope.Layout.Inputs?.Types.GetValueOrDefault(name.ToLowerInvariant()) == 2 ? "Currency" : type;

        // A range has the types of its bounds, as in every other formula.
        object? Bound(object? range)
        {
            var raw = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { [name] = range });
            return (scope.Layout.Inputs?.Bind(raw) ?? raw).GetProperty(name);
        }
    }

    // Conversion may have retained only the first table's column for a bare name.
    private bool Ambiguous(ReportDefinition report, string name)
    {
        if (name.Contains('.')) return false;
        if (!sharedColumns.TryGetValue(report, out var columns))
            sharedColumns.Add(report, columns = PlacedFieldBindings.SharedColumns(report, bareInput: true));
        return columns.Contains(name);
    }

    private Input BindCalculatedInput(Scope scope, XElement[] fields, XNamespace ns, XDocument doc,
        string name, string formulaName, IReadOnlyDictionary<string, string>? readColumns, string? callerName, bool neighbor)
    {
        if (!scope.Layout.Formulas.TryGetValue(formulaName, out var rootFormula))
            throw new NotSupportedException($"Cannot resolve the calculated field {name} in this report.");
        // The converter keeps only one field per sanitized name. Check the owner of
        // each RDL reference, including dependencies used by another calculated field.
        static string Key(string field) => RdlConverter.SubreportRdlName("", field);
        string FormulaKey(string formula) => PrintFieldNames.Own(scope.Definition, "@" + formula) ?? Key(formula);
        var formulas = scope.Definition.Fields.OfType<FormulaField>().ToLookup(f => FormulaKey(f.Name), StringComparer.OrdinalIgnoreCase);
        var totals = scope.Definition.Fields.OfType<RunningTotalField>().Select(t => Key(t.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string rdlFieldName = FormulaKey(formulaName);
        var definition = formulas[rdlFieldName]
            .FirstOrDefault(f => f.Name.Equals(formulaName, StringComparison.OrdinalIgnoreCase));
        var rdlValue = fields.FirstOrDefault(f => rdlFieldName.Equals((string?)f.Attribute("Name"), StringComparison.OrdinalIgnoreCase))
            ?.Element(ns + "Value")?.Value;
        if (definition == null || rdlValue == null)
            throw new NotSupportedException($"Cannot resolve the calculated field {name} in this report.");

        var dataFields = fields.Select(e => e.Element(ns + "DataField")?.Value).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool precomputedRecord = definition.FormulaText.StartsWith("{RptStudioRecordValue", StringComparison.Ordinal) &&
            definition.FormulaText.EndsWith('}');

        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(callerName)) visiting.Add(callerName);
        FormulaEngine.Check? rootCheck = null;
        bool anyReferences = false;
        Validate(formulaName, isRoot: true);

        if (rootCheck!.ResultKind >= 15)
            throw new NotSupportedException($"The calculated field {name} must return a scalar value.");

        // Guard against silent RdlConverter/FormulaTranspiler fallback to =0 or ="" on formulas with bindings.
        if (anyReferences && !precomputedRecord && rdlValue is "=0" or "=\"\"" &&
            definition.FormulaText.Trim() is not ("0" or "\"\""))
            throw new NotSupportedException($"Cannot resolve the calculated field {name} in this report.");

        int kind = rootFormula.ResultKind != 0 ? rootFormula.ResultKind : rootCheck.ResultKind;
        string type = definition.ResultType switch
        {
            "Float64" or "Number" => "Double",
            "Float32" => "Single",
            "Currency" => "Decimal",
            "Date" or "Time" => "DateTime",
            "Byte" or "Int16" or "Int32" or "Int64" or "Integer" or "Single" or "Double" or "Float" or "Decimal" or "Boolean" or "DateTime" or "String" => definition.ResultType,
            null => kind switch
            {
                1 => "Double",
                2 => "Decimal",
                3 => "Boolean",
                4 or 5 or 6 => "DateTime",
                7 => "String",
                _ => throw new NotSupportedException($"Cannot resolve the type of calculated field {name} in this report.")
            },
            _ => throw new NotSupportedException($"Unsupported calculated field type '{definition.ResultType}' for {name}.")
        };
        // The engine stores all three as DateTime. A formula that reads its neighbor needs the
        // original type on both sides of a subtraction, including a date without a time.
        if (type == "DateTime") type = kind switch { 4 => "Date", 5 => "Time", _ => type };
        else if (kind == 2 && type is not ("String" or "Boolean")) type = "Currency";
        return new(name, $"Fields!{rdlFieldName}.Value", type);

        void Validate(string currentName, bool isRoot)
        {
            if (visited.Contains(currentName)) return;
            if (!isRoot && readColumns?.ContainsKey("@" + currentName) == true) return;
            if (!visiting.Add(currentName) || visiting.Count > 128)
                throw new NotSupportedException($"Circular or excessively nested calculated field {name}.");
            if (!scope.Layout.Formulas.TryGetValue(currentName, out var currentFormula))
                throw new NotSupportedException($"Cannot resolve the calculated field {name} in this report.");
            if (isRoot || !precomputedRecord)
            {
                string key = FormulaKey(currentName);
                if (formulas[key].Skip(1).Any())
                    throw new NotSupportedException($"The calculated field @{currentName} is ambiguous in this report.");
                if (totals.Contains(key) || scope.Definition.ConvertDatabaseNulls && fields.Any(f =>
                    f.Element(ns + "DataField") is { } data &&
                    ((string?)f.Attribute("Name"))?.StartsWith(key + "_Stored", StringComparison.OrdinalIgnoreCase) == true &&
                    Key(data.Value.Split('.')[^1]).Equals(key, StringComparison.OrdinalIgnoreCase)))
                    throw new NotSupportedException($"Cannot resolve the calculated field @{currentName} in this report.");
            }
            var check = FormulaEngine.CheckFormulas([currentFormula], scope.Layout.Inputs?.Types, scope.Layout.Functions)[0];
            if (isRoot) rootCheck = check;
            if (check.Error != null)
                throw new NotSupportedException($"@{currentName}: {check.Error}");
            if (check.Variables.Count != 0 || FormulaDependencies.UsesRecord(check) || FormulaDependencies.UsesPage(check) ||
                check.Identifiers.Any(id => id is "whileprintingrecords" or "whilereadingrecords" or "beforereadingrecords" or "currentfieldvalue") ||
                // The report engine has no summary of the group before or after this one.
                check.References.Any(r => r.After || r.Summary != null && neighbor || (r.Summary != null || r.Name.StartsWith('#')) && !PrintedTotals.Is(scope.Layout, currentName)))
                throw new NotSupportedException($"The value of {name} needs a formula calculated before printing.");
            foreach (var reference in check.References)
            {
                anyReferences = true;
                if (reference.Name.StartsWith('#')) continue;
                if (reference.Name.StartsWith('@'))
                {
                    Validate(reference.Name[1..], isRoot: false);
                    continue;
                }
                if (precomputedRecord) continue;
                if (reference.Name.StartsWith('?'))
                {
                    var parameter = scope.Definition.Fields.OfType<ParameterField>()
                        .FirstOrDefault(p => p.Name.TrimStart('?').Equals(reference.Name[1..], StringComparison.OrdinalIgnoreCase));
                    var rdlParam = parameter == null ? null : RdlConverter.ParameterRdlName(parameter);
                    var xml = doc.Descendants(ns + "ReportParameter").FirstOrDefault(e => (string?)e.Attribute("Name") == rdlParam);
                    if (xml == null || xml.Element(ns + "MultiValue")?.Value == "true")
                        throw new NotSupportedException($"Cannot resolve {reference.Name} in calculated field {name} in this report.");
                    continue;
                }
                int dbMatches = dataFields.Count(data =>
                    data.Equals(reference.Name, StringComparison.OrdinalIgnoreCase) ||
                    !reference.Name.Contains('.') && data.Split('.')[^1].Equals(reference.Name, StringComparison.OrdinalIgnoreCase));
                if (dbMatches != 1 || Ambiguous(scope.Definition, reference.Name))
                    throw new NotSupportedException($"Cannot resolve {reference.Name} in calculated field {name} in this report.");
            }
            visiting.Remove(currentName);
            visited.Add(currentName);
        }
    }

    // Strip appended band marks before GroupDrawingPrint.Extend so drawing tooltip keys remain exact.
    internal void ReadBandMarks(Pages pages)
    {
        preReadBandMarks.Clear();
        for (int n = 0; n < pages.Count; n++)
        {
            foreach (PageItem cell in pages[n])
            {
                if (cell.Tooltip is not { } tip) continue;
                int bandAt = tip.IndexOf(prefix + "band|", StringComparison.Ordinal);
                if (bandAt <= 0) continue;
                if (TryParseBandMark(tip.AsSpan(bandAt + prefix.Length + 5), n, out var section))
                    preReadBandMarks[cell] = section;
                cell.Tooltip = tip[..bandAt];
            }
        }
    }

    private static bool TryParseBandMark(ReadOnlySpan<char> bandTag, int page, out SectionMark section)
    {
        section = default!;
        try
        {
            int markScope = ReadNumber(ref bandTag, "report of a section", 0);
            int band = ReadNumber(ref bandTag, "group or Details section", 0);
            int markInstance = ReadNumber(ref bandTag, "subreport instance of a section", 0);
            int record = ReadNumber(ref bandTag, "record number", 0);
            bool breaks = ReadNumber(ref bandTag, "page break after a section", 0) == 1;
            section = new(markScope, markInstance, band, record, page, breaks);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal void Apply(Pages pages, PrintClock clock, List<string> warnings, PrintObjectFlow flow, PrintLineLimits? metrics,
        bool measuring = false, PrintSubreportEdges? edges = null, PrintPaintOrder? paintOrder = null,
        IReadOnlyDictionary<PageItem, decimal?>? pageEndAmounts = null, PrintObjectLooks? looks = null)
    {
        // An earlier pass can know fewer pages. The last one decides.
        DivisionError = null;
        var pageNumbers = pageLabel != null || scripts.Any(s => s.NeedsPage) ? NumberPages(pages) : [];
        if (pageLabel != null)
        {
            for (int n = 0; n < pages.Count; n++)
            {
                var label = pageNumbers[n];
                foreach (var text in pages[n].OfType<PageText>().Where(t => t.Bookmark?.StartsWith(pageLabel, StringComparison.Ordinal) == true))
                {
                    int start = text.Bookmark.IndexOf('|', pageLabel.Length), end = text.Bookmark.IndexOf(EndMark);
                    string index = text.Bookmark[pageLabel.Length..start], printed = text.Bookmark[(start + 1)..end], laidOut = "";
                    if (index.Length == 0)
                    {
                        start = end;
                        end = text.Bookmark.IndexOf(EndMark, start + 1);
                        laidOut = text.Bookmark[(start + 1)..end];
                    }
                    text.Bookmark = end + 1 < text.Bookmark.Length ? text.Bookmark[(end + 1)..] : null!;
                    if (string.IsNullOrEmpty(text.Text)) continue;
                    var (format, language) = index.Length == 0 ? default : pageCounts[int.Parse(index, CultureInfo.InvariantCulture)];
                    string Numbered(int number, string count) => printed.Replace(PageMark.ToString(), number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                        .Replace(CountMark.ToString(), count, StringComparison.Ordinal);
                    // The engine can have written its own page count since the layout. A text that a line limit
                    // or a frame has cut stays as it is.
                    if (laidOut.Length > 0 && text.Text != laidOut && text.Text != Numbered(n + 1, pages.Count.ToString(CultureInfo.InvariantCulture))) continue;
                    text.Text = Numbered(label.Number, Format(JsonSerializer.SerializeToElement(label.Count), format, language));
                }
            }
            if (scripts.Count == 0) return;
        }
        var occurrences = new List<Occurrence>();
        // A subreport's frame has a piece on each page that the subreport reaches, and its formulas run once for all of them.
        var frames = new Dictionary<(int Placement, string Tag), List<PageItem>>();
        var pieces = new Dictionary<PageItem, List<PageItem>>(ReferenceEqualityComparer.Instance);
        var firstSections = new Dictionary<int, (int Row, int Band)>();
        var sections = new List<SectionMark>();
        try
        {
            for (int n = 0; n < pages.Count; n++)
            {
                Dictionary<int, string>? lastDetails = null;
                bool printedDetails = false;
                var cells = pages[n].Cast<PageItem>()
                    .Where(p => p.Tooltip?.Contains(prefix, StringComparison.Ordinal) == true || preReadBandMarks.ContainsKey(p))
                    .OrderBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.ItemNumber);
                foreach (var cell in cells)
                {
                    if (preReadBandMarks.TryGetValue(cell, out var preBand))
                    {
                        if (preBand.Scope == headerScope && preBand.Order < headerBands) firstSections.TryAdd(n, (preBand.Row, preBand.Order));
                        if (preBand.Scope == mainScope && mainDetailRows.Contains(preBand.Order)) printedDetails = true;
                        sections.Add(preBand);
                    }
                    string tip = cell.Tooltip ?? "";
                    int bandAt = tip.IndexOf(prefix + "band|", StringComparison.Ordinal);
                    if (bandAt >= 0)
                    {
                        var bandTag = tip.AsSpan(bandAt + prefix.Length + 5);
                        int markScope = ReadNumber(ref bandTag, "report of a section", 0);
                        int band = ReadNumber(ref bandTag, "group or Details section", 0);
                        int markInstance = ReadNumber(ref bandTag, "subreport instance of a section", 0);
                        int record = ReadNumber(ref bandTag, "record number", 0);
                        bool breaks = ReadNumber(ref bandTag, "page break after a section", 0) == 1;
                        if (markScope == headerScope && band < headerBands) firstSections.TryAdd(n, (record, band));
                        if (markScope == mainScope && mainDetailRows.Contains(band)) printedDetails = true;
                        sections.Add(new(markScope, markInstance, band, record, n, breaks));
                        tip = tip[..bandAt];
                        cell.Tooltip = tip;
                        if (!tip.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    }
                    if (!tip.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    var tag = tip.AsSpan(prefix.Length);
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
                    // The engine numbers each further piece of a frame -1 (Rectangle.SplitAcrossPages).
                    if (cell is PageRectangle)
                    {
                        string mark = tag.ToString();
                        if (cell.ItemNumber == -1 && frames.TryGetValue((id, mark), out var whole))
                        {
                            whole.Add(cell);
                            continue;
                        }
                        pieces[cell] = frames[(id, mark)] = [cell];
                    }
                    string? detail = lastDetails?.GetValueOrDefault(id);
                    if (detail != null) tag = detail.AsSpan();
                    var values = new Dictionary<string, object?>();
                    var site = placements[id];
                    int instance = site.ChildInstance ? ReadNumber(ref tag, "subreport instance", 1) : 0;
                    int row = site.HasRowNumber ? ReadNumber(ref tag, "record number", 0) : 0;
                    bool breakAfter = site.HiddenRecords && ReadNumber(ref tag, "page break after the record", 0) == 1;
                    int groupBreakStart = site.HiddenRecords ? ReadNumber(ref tag, "group break start record", 0) : 0;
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
                    if (pageEndAmounts != null && values.ContainsKey(PrintDisplayFormats.PlacedNumber) &&
                        pageEndAmounts.TryGetValue(cell, out var amount))
                        values[PrintDisplayFormats.PlacedNumber] = amount;
                    // A null input leaves the formatter with no replacement text.
                    // Clear any amount the renderer took from the next page.
                    if (detail != null && values[PrintDisplayFormats.PlacedNumber] == null && cell is PageText footer)
                        footer.Text = "";
                    occurrences.Add(new(cell, id, instance, n, row, recordCount, values, breakAfter,
                        printedDetails && site.SymbolBeforeDetailsOnly, groupBreakStart));
                    printedDetails |= site.MainDetail;
                }
            }
            if (occurrences.Count == 0) return;
            if (!measuring && detailBalances.Count > 0)
                foreach (var instance in occurrences.Where(o => o.RecordCount > 0 && detailBalances.ContainsKey(o.Placement))
                    .GroupBy(o => (Scope: ScopeOf(o), o.Instance)))
                {
                    var byPlacement = instance.ToLookup(o => o.Placement);
                    foreach (var (id, name) in detailBalances)
                    {
                        int scope = instance.Key.Scope;
                        if (name == null || scripts[placements[id].Scripts[0]].Scope != scope) continue;
                        var rows = byPlacement[id];
                        int count = rows.FirstOrDefault()?.RecordCount ?? instance.First().RecordCount;
                        if (rows.Select(o => o.Row).Distinct().Count() >= count) continue;
                        string warning = $"{subreports[scope]}@{name}: print preview could not update this running variable on suppressed detail rows.";
                        if (!warnings.Contains(warning)) warnings.Add(warning);
                    }
                }
            var events = new List<FormulaEngine.PrintEvent>();
            var cellsToFormat = new List<(Occurrence Printed, int[] Results)>();
            // Every run of a value on the page, also a first run that the page header's later run replaces.
            var printedValues = new HashSet<int>();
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
            var computed = FormulaEngine.EvaluatePrintEvents(scripts, layouts, events, clock, Failed, oneSymbolScripts.ContainsKey);

            // A printed value that divides by zero, itself or in a formula it reads, stops the print. A format keeps its saved
            // setting. Only the first failure counts: the formulas after it run without the variables that it lost.
            void Failed(Exception error)
            {
                if (failure != null) return;
                failure = error.Message;
                if (FormulaEngine.FailedEvent(error) is not int at) return;
                var failed = scripts[events[at].Script];
                bool divides = failure == "@" + failed.Name + PrintDivisions.Message;
                failure = subreports[failed.Scope] + failure;
                if (!divides) return;
                var readers = new HashSet<int> { at };
                for (int i = at + 1; i < events.Count; i++)
                    if (events[i].EarlierValues?.Values.Any(readers.Contains) == true) readers.Add(i);
                if (readers.Overlaps(printedValues)) DivisionError = failure;
            }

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
                printedValues.UnionWith(result.Where((_, i) => !tabScripts.Contains(site.Scripts[i]) &&
                    scripts[site.Scripts[i]].Property is null or PrintTextElements.PrintedValue));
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
                var parts = pieces.GetValueOrDefault(printed.Item);
                foreach (var cell in parts ?? flow.Pieces(printed.Item))
                {
                    var format = new PrintedCellFormat(cell, hidden, site.EmptyFillHeight);
                    for (int i = 0; i < site.Scripts.Length; i++)
                    {
                        int id = site.Scripts[i];
                        var script = scripts[id];
                        if (retainRenderedValues.Contains(id)) continue;
                        // A missing display string must leave the field's original text in place.
                        if (script.Property is null or "DisplayString" && Missing(indices[i])) continue;
                        // As with a fixed line, a frame over several pages opens on the first one and closes on the last.
                        if (parts != null && (script.Property == "TopLine" && cell != parts[0] || script.Property == "BottomLine" && cell != parts[^1])) continue;
                        if (script.Property == "SuppressDuplicate")
                        {
                            if (repeated) format.SuppressDuplicate(Result(indices[i]), site.DuplicateRule!.DuplicateDefault);
                        }
                        else if (displayFormats.TryGetValue(id, out var displayTarget))
                        {
                            bool fromFormula = scripts[site.Scripts[0]].Property == null;
                            PrintDisplayFormats.Apply(displayTarget, script.Property!, format, Result(indices[i]),
                                fromFormula, fromFormula ? Result(indices[0]) : default, printed.Values);
                        }
                        else if (textElements.TryGetValue(id, out var element)) format.SetElement(element, script.Property, Result(indices[i]));
                        // Each further part of a split record starts at its own top.
                        else if (script.Property == "VerticalAlignment" && !ReferenceEquals(cell, printed.Item)) continue;
                        else if (script.Property != null)
                        {
                            // As with a record's formula, a result that is no such format leaves the stored one. It must not cost the
                            // report its other print formulas. Without a value to compare, a condition has no result at all.
                            var result = Result(indices[i]);
                            try { format.Set(script.Property, result, hyperlinkScripts.GetValueOrDefault(id), dropShadowDefaults.GetValueOrDefault(id)); }
                            catch (ArgumentException ex)
                            {
                                string warning = $"Print variables: @{script.Name}: {ex.Message}";
                                if (result.ValueKind != JsonValueKind.Null && !warnings.Contains(warning)) warnings.Add(warning);
                                // The stored shadow waits for its formula.
                                if (script.Property is "DropShadow" or "DeltaX" or "DeltaWidth") format.Set(script.Property, DefaultAttribute, null, dropShadowDefaults.GetValueOrDefault(id));
                            }
                        }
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
                    changes.Add(() => format.Apply(flow, metrics, measuring, edges, paintOrder, looks));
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
            preReadBandMarks.Clear();
            // Tooltip strings can contain report data. Always discard these internal markers.
            for (int i = 0; i < pages.Count; i++)
                foreach (PageItem item in pages[i])
                {
                    if (item.Tooltip is not { } tip) continue;
                    int at = tip.IndexOf(prefix, StringComparison.Ordinal);
                    if (at >= 0) item.Tooltip = at == 0 ? "" : tip[..at];
                }
        }
    }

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
                    int page;
                    if (before == null)
                    {
                        if (last + 1 < sections.Count && sections[last + 1].Row < printed[i].Row)
                            page = sections[last + 1].Page;
                        else if (printed[i].GroupBreakStartRow > 0 && row < printed[i].GroupBreakStartRow && printed[i].Page > 0)
                            page = printed[i].Page - 1;
                        else
                            page = printed[i].Page;
                    }
                    else if (before.BreakAfter)
                        page = before.Page + 1;
                    else if (printed[i].GroupBreakStartRow > 0 && before.Row < printed[i].GroupBreakStartRow &&
                        row >= printed[i].GroupBreakStartRow && before.Page < printed[i].Page)
                        page = printed[i].Page;
                    else
                        page = before.Page;
                    // On the page of the record printed before it, the symbol is already used up.
                    if (i == 0 || page != printed[i - 1].Page) used.Add((run.Key.Placement, run.Key.Instance, page));
                }
        }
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
}
