// Adapted from Majorsilence.Crystal.RptEngine v0.5.0 under the MIT license.
// Copyright (c) 2026 Peter Gill. See PRINTING-LICENSES.txt.
using System.Data;
using RptStudio.Core;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The upstream public export API reparses the binary. Accept the corrected in-memory
// field placements while retaining its pagination, selection, ranking and subreport behavior.
internal sealed class ModelPrinter(ReportDefinition report, RuntimeOverrides overrides, IReadOnlySet<string> rangeNames,
    PrintConditionalFormats.Plan? originalFormats, PrintClock printClock, ReportLayout? layout,
    IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, IReadOnlyDictionary<ReportDefinition, PrintRecordFormulas.Opening>? openings)
{
    static ModelPrinter() => Majorsilence.Crystal.RptEngine.ReportEngine.Init();

    private readonly List<string> warnings = [];
    private readonly HashSet<string> missingData = [];
    private readonly HashSet<LayoutObject> drawnCharts = new(ReferenceEqualityComparer.Instance);
    private readonly SubreportCompilation compilation = new();
    private string? childError;
    private PrintConditionalFormats.Plan? recordErrors;

    // A print owns its compilation and diagnostics. No report state crosses print requests.
    internal static Task<PrintedReport> RenderAsync(ReportDefinition report, RuntimeOverrides overrides,
        IReadOnlySet<string> rangeNames, PrintConditionalFormats.Plan? formats = null, PrintClock? printClock = null,
        ReportLayout? layout = null, IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading = null,
        IReadOnlyDictionary<ReportDefinition, PrintRecordFormulas.Opening>? openings = null) =>
        new ModelPrinter(report, overrides, rangeNames, formats, printClock ?? PrintClock.Read(), layout, reading, openings).RenderAsync();

    private void RecordError(string message) => childError ??= message;

    private async Task<PrintedReport> RenderAsync()
    {
        if (originalFormats != null) warnings.AddRange(originalFormats.Warnings);
        using var calls = PrintEngineCalls.Begin();
        var directory = Directory.CreateTempSubdirectory("rptstudio-print-");
        try
        {
            using var fontSizes = originalFormats == null ? null : new PrintFontSize(report.PrinterName != null);
            using var pagination = new PrintPagination(report.Page, printClock, warnings);
            using var matrixFormats = new PrintCrossTabFormats(printClock, overrides);
            using var bands = new PrintAllRecords.Bands();
            var plan = await PrepareAsync(directory.FullName, pagination);
            using var output = new MemoryStreamGen();
            var links = await pagination.RenderAsync(plan, output, originalFormats, fontSizes, recordErrors);
            if ((childError ?? plan.Variables?.DivisionError) is { } error) throw new ArgumentException(error);
            matrixFormats.ThrowIfError();
            byte[] bytes = FinishPdf((MemoryStream)output.GetStream(), pagination.Patterns.Active || pagination.Sheets.HasHairlines, PrintedReport.MaxPdfSize);
            var graphics = layout == null ? [] : PrintGraphicWarnings.Read(layout, drawnCharts);
            return new(bytes, [.. warnings.Concat(matrixFormats.Warnings).Concat(calls.Problems).Concat(missingData).Distinct(), .. graphics]) { Links = links };
        }
        // A subreport the engine could not compile fails only where it prints: a hidden one, or one
        // that is never reached, prints as before.
        catch (Exception e) when (childError != null && e is SubreportMessages.Stopped or NullReferenceException) { throw new ArgumentException(childError, e); }
        catch (Exception e) when (compilation.Explain(e) is { } error) { throw error; }
        finally { directory.Delete(recursive: true); }
    }

    internal static byte[] FinishPdf(MemoryStream pdf, bool restroke, int limit)
    {
        const string tooLarge = "The printed PDF exceeds 32 MiB. Choose fewer preview rows.";
        if (pdf.Length > limit) throw new InvalidDataException(tooLarge);
        byte[] bytes = pdf.ToArray();
        if (!restroke) return bytes;
        // Recompressing a shorter content stream can still grow the PDF.
        bytes = PrintLinePatterns.Stroke(bytes);
        if (bytes.Length > limit) throw new InvalidDataException(tooLarge);
        return bytes;
    }

    private static void ApplyLayout(ReportDefinition report, ref string main, Dictionary<string, string> children,
        Func<ReportDefinition, ReportLayout?> scopeFor, PrintConditionalFormats.Plan? formats, PrintCaptionDecorations decorations,
        PrintReportFooterBreaks footers, DateTime printed)
    {
        var footerReports = report.Sections.Where(s => s.Type == SectionType.PageFooter).SelectMany(s => s.Objects)
            .OfType<SubreportObject>().Select(s => s.Report).OfType<ReportDefinition>().ToHashSet();
        string Rewrite(ReportDefinition definition, string rdl, string scope)
        {
            var layout = scopeFor(definition);
            rdl = PrintTopN.Gather(definition, PrintGroupOrders.Rewrite(definition, rdl));
            var updated = PrintPlainCaptions.ApplySingleLineIndents(definition, layout, rdl);
            updated = PrintGroupStatistics.Rewrite(updated, formats);
            if (formats != null) updated = formats.TextElements.Rewrite(definition, layout, printed, updated);
            updated = PrintTopN.Rewrite(definition, updated);
            updated = PrintGroupNames.DateCaptions(definition, updated);
            updated = PrintCrossTabFormats.Rewrite(definition, layout, updated, formats?.Looks);
            updated = PrintSectionPageBreaks.Rewrite(definition, PrintRunningTotals.Apply(definition, updated), footers, scope, layout);
            // A subreport in the page footer prints one page there, with its own page numbers. The converter
            // writes them so, and the fields written since need the same.
            if (footerReports.Contains(definition))
                updated = updated.Replace("Globals!PageNumber", "1", StringComparison.Ordinal).Replace("Globals!TotalPages", "1", StringComparison.Ordinal);
            updated = PrintChartText.Apply(layout, updated);
            if (!ReferenceEquals(definition, report)) updated = PrintAuthoredChart.Apply(definition, updated, null, layout, null, subreport: true);
            updated = PrintObjectLooks.FillSubreports(definition, updated);
            if (formats != null) updated = formats.ApplyImages(definition, scope, updated);
            return decorations.Mark(definition, layout, updated);
        }

        main = PrintBlankSections.RepeatPageHeader(report, Rewrite(report, main, "Report"));
        Visit(report, "Report");
        void Visit(ReportDefinition parent, string scope)
        {
            foreach (var placements in parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
                .Where(s => s.Report != null).GroupBy(s => s.SubreportName, StringComparer.Ordinal))
            {
                // Such a subreport prints in a report of its own when someone opens it. This print has only its caption.
                if (placements.All(p => p.OnDemand)) continue;
                var placement = placements.First();
                var name = RdlConverter.SubreportRdlName(scope + "_", placement.SubreportName);
                if (!children.TryGetValue(name, out var rdl)) continue;
                children[name] = Rewrite(placement.Report!, rdl, name);
                Visit(placement.Report!, name);
            }
        }
    }

    // Whether this print shows a design. A subreport that opens on demand prints in a report of its own, and a hidden one never.
    private static bool Prints(ReportDefinition report, ReportDefinition design) => report == design ||
        report.Sections.Where(s => !PrintMissingColumns.Hidden(s)).SelectMany(s => s.Objects).OfType<SubreportObject>()
            .Any(s => !s.OnDemand && !PrintMissingColumns.Hidden(s) && s.Report != null && Prints(s.Report, design));

    // Prepare the model and row bindings once. Only the engine report is recreated between passes.
    private async Task<PrintPagination.Plan> PrepareAsync(string tempDir, PrintPagination pagination)
    {
        // Field placement can create a local format plan. Final pagination still uses the caller's plan.
        var formats = originalFormats;
        warnings.AddRange(RenderPrep.ApplyBakeTimeOverrides(report, overrides));
        // Interval predicates already have typed bounds. The upstream coercer handles scalars.
        var scalars = rangeNames.Count == 0 ? report : new ReportDefinition { Fields = report.Fields
            .Where(f => f is ParameterField && !rangeNames.Contains(f.Name)).ToList() };
        var scalarValues = rangeNames.Count == 0 ? overrides.Parameters : overrides.Parameters
            .Where(p => !rangeNames.Contains(p.Key)).ToDictionary();
        var (parms, parameterWarnings) = ParameterCoercion.Coerce(scalars, scalarValues);
        warnings.AddRange(parameterWarnings);
        var companions = SubreportCompanions.Resolve(report, overrides.SubreportData.Keys.Any(PrintData.IsScope));
        var printModel = companions?.Report ?? report;
        compilation.Placements = SubreportCompilation.PlacementsOf(printModel);
        var scopes = layout == null ? null : PrintData.Scopes(printModel, layout, overrides, companions);
        if (scopes != null)
            foreach (var (definition, scope) in scopes)
            {
                PrintCrossTabFormats.Bind(definition, scope.Layout, scope.Tables, prints: Prints(printModel, definition));
                PrintNumberSpacing.Apply(definition, scope.Layout);
            }
        // The layout has no prompts after a read pass.
        var childAnswers = PrintParameters.RewriteSubreportOptionalParameters(printModel, overrides, rangeNames, definition =>
            scopes?.GetValueOrDefault(definition).Layout is { } own ? (reading?.GetValueOrDefault(own)?.Source ?? own).Inputs?.Prompts : null);
        // Resolve native column types before colliding link sources become formula aliases.
        var numericDetailLinks = PrintSubreportParameters.NumericDetailLinks(printModel, layout);
        PrintSubreportParameters.BindFormulaSources(printModel);
        var subreportData = companions?.Bind(overrides, warnings) ?? RenderPrep.SubreportDataByCompanion(report, overrides, warnings);
        var missingByStem = PrintData.MissingSubreportWarnings(printModel, overrides, compilation.Placements, subreportData, companions);

        var rootData = overrides.Data == null ? null : TableJoiner.QualifyColumns(report, overrides.Data);
        var blankSections = PrintBlankSections.Prepare(printModel, rootData, subreportData, PrintData.AvailableCells(overrides));

        // Rendered offline, twice over. The template names its own database, and a host
        // rendering uploaded templates must never open a connection one asks for: the RDL is
        // written without the connection string, and the engine's skip flag below makes its
        // connect path return before opening anything, so neither change alone is load-bearing.
        // Data comes from SetData; a dataset given none renders empty.
        string mainRdl;
        Dictionary<string, string> subreportRdls;
        var names = PrintRunningTotalNames.Choose(printModel);
        var runningTotals = overrides.Data == null ? null : PrintRunningTotals.Plan(printModel, layout, names);
        PrintRunningTotalNames.Bind(printModel, names);
        var totalNames = new Dictionary<ReportDefinition, Dictionary<string, string>?> { [printModel] = names };
        // Each embedded subreport computes its own running totals, for each instance it prints.
        var childTotals = new Dictionary<ReportDefinition, PrintRunningTotals>();
        foreach (var child in PrintData.Descendants(printModel).Select(s => s.Report).OfType<ReportDefinition>().Distinct())
        {
            var childNames = PrintRunningTotalNames.Choose(child);
            if (subreportData.Count > 0 && PrintRunningTotals.Plan(child, scopes?.GetValueOrDefault(child).Layout, childNames) is { } childPlan)
                childTotals[child] = childPlan;
            PrintRunningTotalNames.Bind(child, childNames);
            totalNames[child] = childNames;
        }
        PrintGroupOrders.BindFormulas(printModel);
        PrintFieldNames.Choose(printModel, report);
        using (var footers = new PrintReportFooterBreaks(printModel, definition => scopes?.GetValueOrDefault(definition).Layout))
        {
            using (var statistics = new PrintGroupStatistics.Scope())
            using (var fields = new PrintFormulaPlacements())
            using (var specials = new PrintSpecialFields(printModel, scopes?.Keys.ToArray() ?? []))
            using (var divisions = new PrintDivisions())
            {
                if (scopes != null)
                    foreach (var (definition, scope) in scopes)
                    {
                        var placements = compilation.Placements.Values.Where(p => p.Report == definition).ToArray();
                        // An on-demand subreport selects its records when someone opens it.
                        if (placements.Length == 0 || placements.Any(p => !p.OnDemand))
                            ConvertedSelection.Bind(definition, scope.Layout, scope.Tables.Any(t => t.Rows.Count > 0),
                                scope.Layout.Scripts.Any(s => s.Kind == "Saved data selection" && s.Text.Length > 0) ? null : scope.Layout.Selections.Record,
                                placements.Length == 0 ? null : (companions?.Source(placements[0]) ?? placements[0]).SubreportName);
                        statistics.Mark(definition, scope.Layout, ref formats, warnings);
                        fields.Mark(definition, scope.Layout, ref formats);
                        specials.Mark(definition, scope.Layout, printClock.Moment);
                        divisions.Mark(definition, scope.Layout, SubreportMessages.Prefix(printModel, definition), totalNames.GetValueOrDefault(definition), reading?.GetValueOrDefault(scope.Layout), ref formats);
                        // A division check must test the same group name as the formula it guards.
                        specials.MarkGroupCalls(definition);
                    }
                pagination.Patterns.Mark(printModel);
                (mainRdl, subreportRdls) = divisions.Convert(printModel, () => PrintFieldNames.ConvertReport(printModel,
                    () => PrintPageFooter.PaintBands(printModel, () => RenderPrep.ConvertWithSubreports(printModel, omitConnections: true, keyedDescriptions: true, rowSentinel: true))), formats);
                if (divisions.Active) recordErrors = formats;
                pagination.Edges.RetainSideColumns(printModel, layout, subreportRdls);
                fields.Rewrite(ref mainRdl, subreportRdls);
                specials.Rewrite(ref mainRdl, subreportRdls);
            }
            ApplyLayout(printModel, ref mainRdl, subreportRdls, definition => scopes?.GetValueOrDefault(definition).Layout, formats, pagination.Decorations, footers, printClock.Moment);
            mainRdl = pagination.Sheets.Mark(mainRdl, printModel);
            // Child matrices share the final parent pages. Tag their cells before
            // the parent runs so the split uses the child's actual page position.
            foreach (string name in subreportRdls.Keys.ToList())
                subreportRdls[name] = pagination.Sheets.Mark(subreportRdls[name]);
            // A marked blank footer already has its own row. Count unmarked blanks
            // while the conversion markers still distinguish the two.
            SubreportCompanions.ApplyFooterRoom(printModel, subreportRdls, layout);
        }
        mainRdl = PrintSubreportParameters.SkipMissingParentLinks(numericDetailLinks, mainRdl);
        // A fixed box can cut the groups away. The rows are still prepared with the whole subreport.
        var wholeRdls = new Dictionary<string, string>(StringComparer.Ordinal);
        mainRdl = PrintFixedSubreports.Apply(printModel, layout, mainRdl, subreportRdls,
            definition => scopes?.GetValueOrDefault(definition).Layout, pagination.Edges, wholeRdls);
        SubreportCompanions.ApplyBlankSuppression(printModel, subreportRdls);
        var keptChildren = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (placement, child, design) in PrintReportFooterBreaks.Placements(printModel, scopes?.GetValueOrDefault(printModel).Layout))
        {
            if (design?.FormatIndex == null) continue;
            var stem = RdlConverter.SubreportRdlName("Report_", placement.SubreportName);
            if (!design.KeepObjectTogether) pagination.Continuation.Splitting.Add(stem);
            else if (formats?.Frames(placement) != true && PrintKeptSubreport.CanKeep(printModel, placement, child, design)) keptChildren.Add(stem);
        }
        var (resolvedBalances, unresolvedBalances, printedFooters) = PrintBalances.Apply(printModel, ref mainRdl, subreportRdls,
            definition => scopes?.GetValueOrDefault(definition).Layout);
        // Crystal's Time functions in terms the engine has; the probes below run it on these too.
        mainRdl = PrintTimeFunctions.Rewrite(mainRdl);
        foreach (var name in subreportRdls.Keys.ToList()) subreportRdls[name] = PrintTimeFunctions.Rewrite(subreportRdls[name]);

        PrintAllRecords? counts = null;
        formats?.PlaceSuppress(mainRdl, subreportRdls);
        if (rootData != null) (mainRdl, counts) = await PrintAllRecords.PlanAsync(printModel, layout, formats?.HoldSuppress(mainRdl) ?? mainRdl, mainRdl, "Report", printedFooters);
        mainRdl = formats?.ReleaseSuppress(mainRdl, "Report") ?? mainRdl;
        if (rootData != null && layout != null && reading?.GetValueOrDefault(layout) is { } mainRead)
            await mainRead.WarnBeforeSelectionAsync(mainRdl, rootData, parms, warnings);

        var linkedSelections = new Dictionary<string, PrintGroupSelection.Linked>(StringComparer.Ordinal);
        var childTotalStems = new Dictionary<string, PrintRunningTotals>(StringComparer.Ordinal);
        // Formula inputs for a group filter live only for that invocation.
        long availableCells = PrintData.AvailableCells(overrides);
        // A subreport's group selection and top/bottom N run over the rows its own record selection keeps.
        if (subreportData.Count > 0)
        {
            foreach (var (stem, placement, missingValue, parentKeys) in PrintSubreportParameters.DataPlacements(printModel, mainRdl,
                subreportRdls, subreportData, companions, parms, definition => scopes?.GetValueOrDefault(definition).Layout))
            {
                var child = placement.Report!;
                string prefix = SubreportMessages.Prefix(placement);
                subreportRdls[stem] = PrintSubreportParameters.RequireParentKeys(parentKeys, subreportRdls[stem]);
                string? cut = null;
                string childRdl = subreportRdls[stem];
                if (wholeRdls.TryGetValue(stem, out var whole))
                    (childRdl, cut) = (PrintSubreportParameters.RequireParentKeys(parentKeys, PrintTimeFunctions.Rewrite(whole)), childRdl);
                (subreportRdls[stem], var childCounts) = await PrintAllRecords.PlanAsync(child, scopes?.GetValueOrDefault(child).Layout, formats?.HoldSuppress(subreportRdls[stem]) ?? subreportRdls[stem], childRdl, stem, printedFooters);
                subreportRdls[stem] = formats?.ReleaseSuppress(subreportRdls[stem], stem) ?? subreportRdls[stem];
                if (cut == null) childRdl = subreportRdls[stem];
                else cut = subreportRdls[stem];
                var supplied = placement.ParameterValueOverrides;
                var childValues = overrides.Parameters;
                System.Collections.IDictionary? staticValues = null;
                if (supplied.Count > 0)
                {
                    childValues = new(overrides.Parameters, StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in supplied) childValues[pair.Key] = pair.Value;
                    // Linked parameters can vary for each parent row. Probe the child filter
                    // once only when every parameter has an explicit value for this placement.
                    if (child.Fields.OfType<ParameterField>().All(p => supplied.GetValueOrDefault(p.Name) != null))
                        staticValues = ParameterCoercion.Coerce(child, supplied).Values;
                }
                var childLayout = scopes?.GetValueOrDefault(child).Layout;
                var ordered = formats?.Ordered.GetValueOrDefault(companions?.Original(stem) ?? child);
                var readPass = childLayout == null ? null : reading?.GetValueOrDefault(childLayout);
                var opening = openings?.GetValueOrDefault(companions?.Original(stem) ?? child);
                var totals = childTotals.GetValueOrDefault(child) is { } plan && plan.PrepareInstances(subreportRdls[stem], warnings) ? plan : null;
                if (totals != null) childTotalStems[stem] = totals;
                // Two places of one subreport can have different values of their own, and their cells print after both are prepared here.
                bool cells = PrintCrossTabFormats.ReadsParameter(childLayout) && child.Fields.OfType<ParameterField>().Any();
                string place = companions?.PlacementName(stem) ?? placement.SubreportName;
                string? missing = subreportData[stem].Rows.Count == 0 ? null : PrintSubreportParameters.MissingAnswer(placement, place);
                var indirect = subreportData[stem].Rows.Count == 0 ? null :
                    PrintSubreportParameters.MissingFormulaAnswers(placement, place, readPass?.Source ?? childLayout, missingValue);
                if (missing != null || indirect != null || subreportData[stem].HasErrors || readPass != null || opening != null || cells || staticValues == null && (ordered != null || PrintCrossTabFormats.NeedsOrder(childLayout) ||
                    !string.IsNullOrWhiteSpace(child.GroupSelectionFormula) || totals != null || child.Groups.Any(g => g.TopN != null || RdlConverter.GroupsByRun(child, g))) && child.Fields.OfType<ParameterField>().Any())
                {
                    linkedSelections[stem] = new(child, childRdl, subreportData[stem], childValues, printClock, childLayout, ordered, availableCells, readPass, message => RecordError(SubreportMessages.Add(prefix, message)),
                        totals, warnings, cut, opening, childCounts, prefix, missing, indirect, childAnswers.GetValueOrDefault(placement),
                        readPass?.OrderFor(parentKeys), placement.Links.Count > 0);
                    continue;
                }
                PrintCrossTabFormats.Open(child, childLayout, readPass?.Source, childValues, prefix);
                int warned = warnings.Count;
                subreportData[stem] = await SubreportMessages.RunAsync(prefix, async () =>
                {
                    var prepared = await PrintGroupSelection.PrepareRowsAsync(child, childRdl, subreportData[stem], staticValues, childValues, printClock, childLayout,
                        availableCells: availableCells, warnings: warnings, cut: cut, counts: childCounts);
                    if (totals != null) prepared = await totals.FillAsync(child, subreportRdls[stem], prepared, staticValues, childValues, printClock, warnings);
                    return ordered == null ? prepared : await ordered.ApplyAsync(child, totals?.WithColumns(childRdl) ?? childRdl, prepared, staticValues, childValues, printClock, warnings);
                });
                SubreportMessages.Name(warnings, warned, prefix);
            }
        }

        await PrintBlankSections.BindAsync(blankSections, rootData, subreportData, mainRdl, subreportRdls, parms, tempDir, linkedSelections);
        var printRdl = mainRdl;
        var printSubreports = subreportRdls.Count > 0 ? new Dictionary<string, string>(subreportRdls, StringComparer.Ordinal) : null;
        formats?.RewriteRdl(ref printRdl, printSubreports);
        var drilldowns = PrintDrilldowns.Mark(printModel, layout, ref printRdl);
        string? hideFooter = PrintPageFooter.Apply(printModel, ref printRdl, warnings, layout);
        var drawings = GroupDrawingPrint.Mark(printModel, ref printRdl, rootData?.Rows.Count > 0, printSubreports, formats?.Cells, hideFooter);

        var rangeParameters = rangeNames.Count == 0 ? null : overrides.Parameters.Where(p => rangeNames.Contains(p.Key))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        var variables = PrintVariables.Mark(printModel, layout, ref printRdl, printSubreports, formats, warnings, reading, drilldowns, rangeParameters, resolvedBalances);

        formats?.ApplyLineLimits(ref printRdl, printSubreports);
        foreach (var (stem, name) in unresolvedBalances)
            if (variables?.Evaluates(stem, name) != true)
            {
                string warning = $"@{name}: print preview could not resolve the evaluation order for this running variable.";
                if (!warnings.Contains(warning)) warnings.Add(warning);
            }

        // The formats, drawings and variables above transpile formulas of their own.
        // Rewrite Crystal's Time functions before running-total page-footer probes compile printRdl.
        printRdl = PrintTimeFunctions.Rewrite(printRdl);
        var printed = printSubreports ?? subreportRdls;
        foreach (var name in printed.Keys.ToList()) printed[name] = PrintTimeFunctions.Rewrite(printed[name]);
        foreach (var (stem, totals) in childTotalStems)
            if (printed.TryGetValue(stem, out var childRdl)) printed[stem] = totals.Rewrite(childRdl);

        DataTable? rows = null;
        if (rootData != null)
        {
            var ordered = formats?.Ordered.GetValueOrDefault(report);
            var prepared = await PrintGroupSelection.PrepareRowsAsync(report, mainRdl, rootData, parms, overrides.Parameters, printClock, layout,
                availableCells: availableCells, warnings: warnings, counts: counts);
            rows = runningTotals == null ? prepared : await runningTotals.ApplyAsync(report, mainRdl, prepared, parms, overrides.Parameters, printClock, warnings);
            // The running totals read the formats of the page footer from their own rows.
            if (ordered != null)
                rows = await ordered.ApplyAsync(report, runningTotals?.WithColumns(mainRdl) ?? mainRdl, rows, parms, overrides.Parameters, printClock, warnings, own: rows != prepared);
            if (runningTotals != null) printRdl = await runningTotals.RewriteAsync(printRdl, warnings);
            printRdl = await PrintNestedChart.ApplyAsync(printModel, layout, mainRdl, printRdl, rows, parms, drawnCharts);
            var charted = PrintChartPalette.NeedsSelection(printModel, layout)
                ? await SelectionProbe.SelectedIndicesAsync(mainRdl, rows, parms) : null;
            printRdl = PrintChartPalette.Apply(printModel, printRdl, rows, layout, charted);
            // A group selection can remove and renumber rows. Probe the record filter on
            // the original table so its indices still include records in discarded groups.
            var authored = rows == rootData ? charted : null;
            if (authored == null && PrintAuthoredChart.NeedsSelection(printModel, layout))
                authored = await SelectionProbe.SelectedIndicesAsync(mainRdl, rootData, parms);
            var groupOrder = await PrintAuthoredChart.GroupOrderAsync(printModel, mainRdl, rows, layout, parms);
            printRdl = PrintAuthoredChart.Apply(printModel, printRdl, rootData, layout, authored, groupOrder: groupOrder);
        }
        else printRdl = PrintAuthoredChart.Apply(printModel, printRdl, null, layout, null);

        if (pagination.Patterns.NeedsRewrite)
        {
            printRdl = pagination.Patterns.Rewrite(printRdl);
            foreach (var name in printed.Keys.ToList()) printed[name] = pagination.Patterns.Rewrite(printed[name]);
        }
        if (formats != null) printRdl = await PrintObjectLooks.SettleFramesAsync(printRdl, printed, rows, () => SelectionProbe.SelectedIndicesAsync(mainRdl, rows!, parms));
        pagination.Edges.Mark(printModel, ref printRdl, printed);
        pagination.PageBreaks.Mark(printModel, ref printRdl);
        pagination.PaintOrder.Mark(printModel, ref printRdl, printed);
        formats?.Looks.Finish(ref printRdl, printed);
        // The cell marks go on last: a split cell copies everything from its first cell mark on.
        drawings?.MarkCells(ref printRdl, printed);

        return new(Load, drawings, variables, drilldowns, runningTotals);

        async Task<Report> Load(bool measure)
        {
            // Earlier passes can measure a child that is hidden on the final page.
            missingData.Clear();
            foreach (var (name, rdl) in printSubreports ?? subreportRdls)
            {
                string childRdl = PrintConditionalFormats.ScopeOutsideDataRegions(PrintAllRecords.Finish(
                    HtmlFontSize.Rewrite(pagination.Flow.Rewrite(name, pagination.VisibleRecords.ApplyGroupLayout(name, rdl), measure))));
                if (keptChildren.Contains(name) && subreportData.TryGetValue(name, out var data) && data.Rows.Count > 0)
                    childRdl = PrintKeptSubreport.Apply(childRdl);
                File.WriteAllText(Path.Combine(tempDir, name + ".rdl"), SubreportCompilation.ForEngine(childRdl));
            }

            // The continuation's markers go on last, so they are the first read after pagination.
            string main = HtmlFontSize.Rewrite(pagination.Continuation.Rewrite(pagination.FooterRecords.Rewrite(pagination.Flow.Rewrite("Report", pagination.VisibleRecords.ApplyGroupLayout("Report", printRdl), measure), variables, rows, formats?.Constants, warnings)));
            if (counts?.HasRegions == true) main = PrintConditionalFormats.ScopeOutsideDataRegions(PrintAllRecords.Finish(main));
            var engineReport = await compilation.ParseAsync(main, tempDir, (printSubreports ?? subreportRdls).Keys);
            pagination.Continuation.Attach(engineReport);
            if (rows != null) await PrintAllRecords.SetDataAsync(engineReport, rows, "Report");

            // A subreport's data. The engine raises SubreportDataRetrieval as each subreport is
            // about to fetch its data, with the report switched to that subreport's definition, so
            // a table set on its dataset then is what it renders from; its Description is the
            // companion's stem, written for this. Each companion also gets a one-row sentinel
            // for blank footer sections and empty children. The engine draws a subreport's body only
            // when some dataset of it has a row: Crystal prints a subreport's headers and footers
            // however few rows it has (#38). With a handler attached the engine stops caching a
            // subreport's data between its instances, since the handler might change it.
            if (subreportRdls.Count > 0)
            {
                // The sentinel value identifies this child even when consecutive parent rows have the same link.
                int instance = 0;
                engineReport.SubreportDataRetrieval += (_, e) =>
                {
                    // The report engine leaves the rest of the report out after an error here.
                    try { Supply(e.Report); }
                    catch (Exception error) { RecordError(SubreportMessages.Add(SubreportMessages.Prefix(compilation.Placements.GetValueOrDefault(e.Report.Description ?? "")), error.Message)); }
                };
                void Supply(Report child)
                {
                    if (child.DataSets?[RdlConverter.RowSentinelDataSetName] is { } sentinel)
                        sentinel.SetData(SentinelRow(++instance)).GetAwaiter().GetResult();
                    if (child.Description is not string stem) return;
                    if (missingByStem.TryGetValue(stem, out var message)) missingData.Add(message);
                    if (subreportData.TryGetValue(stem, out var table)
                        && child.DataSets?["DataSet1"] is not null)
                    {
                        if (linkedSelections.TryGetValue(stem, out var selection))
                            table = selection.RowsAsync(child, instance).GetAwaiter().GetResult();
                        PrintAllRecords.SetDataAsync(child, table, stem).GetAwaiter().GetResult();
                    }
                }
            }

            await engineReport.RunGetData(parms ?? new System.Collections.Hashtable());
            return engineReport;
        }
    }

    // The one row a subreport's sentinel dataset gets (see RdlConverter.RowSentinel).
    private static DataTable SentinelRow(int instance)
    {
        var table = new DataTable();
        table.Columns.Add("Row", typeof(int));
        table.Rows.Add(instance);
        return table;
    }

}
