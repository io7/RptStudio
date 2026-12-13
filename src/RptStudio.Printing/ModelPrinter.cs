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
internal static class ModelPrinter
{
    static ModelPrinter() => Majorsilence.Crystal.RptEngine.ReportEngine.Init();

    internal static async Task<PrintedReport> RenderAsync(ReportDefinition report, RuntimeOverrides overrides, IReadOnlySet<string> rangeNames, PrintConditionalFormats.Plan? formats = null, PrintClock? printClock = null, ReportLayout? layout = null, IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading = null)
    {
        var warnings = new List<string>();
        var missingData = new HashSet<string>();
        if (formats != null) warnings.AddRange(formats.Warnings);
        var directory = Directory.CreateTempSubdirectory("rptstudio-print-");
        var compilation = new SubreportCompilation();
        try
        {
            using var fontSizes = formats == null ? null : new PrintFontSize(report.PrinterName != null);
            using var flow = new PrintObjectFlow();
            using var visibleRecords = new PrintVisibleRecords();
            var decorations = new PrintCaptionDecorations();
            using var continuation = new PrintSubreportContinuation();
            var edges = new PrintSubreportEdges(report.Page);
            var patterns = new PrintLinePatterns();
            var clock = printClock ?? PrintClock.Read();
            using var matrixFormats = new PrintCrossTabFormats(clock, overrides);
            var sheets = new PrintCrossTabSheets(report.Page);
            string? childError = null;
            var (loaded, drawings, variables, drilldowns, reload, runningTotals) = await LoadAsync(report, overrides, directory.FullName, warnings, missingData, rangeNames, formats, clock, layout, reading, flow, visibleRecords, decorations, continuation, edges, patterns, sheets, compilation, message => childError ??= message);
            using var output = new MemoryStreamGen();
            IReadOnlyList<SubreportLink> links = [];
            for (int pass = 0; ; pass++)
            {
                using var result = pass == 0 ? loaded : await reload!();
                visibleRecords.Reset();
                using var lineLimits = formats?.HasLineLimits == true || flow.NeedsMeasurement && variables != null ? new PrintLineLimits(result) : null;
                // RunRender lays out and writes the pages in one call, in the current culture, so it is only
                // used where the PDF writer works in that culture (PdfCulture).
                if (PdfCulture.CurrentWritesPdf && drawings is null && variables is null && drilldowns is null && runningTotals?.HasPageFooters != true && fontSizes?.HasJustifiedFields != true && formats?.HasRecordErrors != true && formats?.HasDynamicGeometry != true && !decorations.HasCaptions && !continuation.Active && !edges.Active && !sheets.Active)
                    await result.RunRender(output, OutputPresentationType.PDF);
                else
                {
                    using var pages = await result.BuildPages();
                    // First the continuation: its copies of the parent's page header and footer keep the running totals' marks,
                    // so a copied page footer total gets its own page's value. Read the temporary
                    // tooltip marks in reverse order before applying variable formats.
                    continuation.Complete(pages);
                    edges.ReadMarks(pages);
                    runningTotals?.ReadMarks(pages);
                    flow.BindPieces(pages);
                    formats?.CheckRecordErrors(pages);
                    var shadows = formats?.ApplyGeometry(pages);
                    if (fontSizes?.HasJustifiedFields == true) fontSizes.Justify(pages);
                    drawings?.Extend(pages);
                    variables?.Apply(pages, clock, warnings, flow, lineLimits);
                    runningTotals?.ApplyPages(pages);
                    // Suppress If Duplicated starts over on a new page. A newly visible field can
                    // move the next page break, so use the final page assignments to settle the layout.
                    if (reload != null && flow.Replan())
                    {
                        if (pass < 7) continue;
                        warnings.Add("Conditional object visibility did not settle after eight pagination passes.");
                    }
                    if (shadows != null)
                        foreach (var (page, item) in shadows) PrintConditionalFormats.Plan.InsertDropShadow(page, item);
                    sheets.Split(pages);
                    links = drilldowns?.Read(pages, clock.StartedAt) ?? [];
                    if (decorations.HasCaptions) await decorations.Apply(result, pages);
                    await PdfCulture.Write(() => edges.Render(result, output, pages));
                }
                if (childError != null) throw new ArgumentException(childError);
                matrixFormats.ThrowIfError();
                break;
            }
            var pdf = (MemoryStream)output.GetStream();
            if (pdf.Length > PrintedReport.MaxPdfSize) throw new InvalidDataException("The printed PDF exceeds 32 MiB. Choose fewer preview rows.");
            byte[] bytes = patterns.Active ? PrintLinePatterns.Stroke(pdf.ToArray()) : pdf.ToArray();
            return new(bytes, warnings.Concat(missingData).Distinct().ToList()) { Links = links };
        }
        // A subreport the engine could not compile fails only where it prints: a hidden one, or one
        // that is never reached, prints as before.
        catch (Exception e) when (compilation.Explain(e) is { } error) { throw error; }
        finally { directory.Delete(recursive: true); }
    }

    private static void ApplyLayout(ReportDefinition report, ref string main, Dictionary<string, string> children,
        Func<ReportDefinition, ReportLayout?> scopeFor, PrintConditionalFormats.Plan? formats, PrintCaptionDecorations decorations,
        PrintReportFooterBreaks footers)
    {
        string Rewrite(ReportDefinition definition, string rdl, string scope)
        {
            var layout = scopeFor(definition);
            var updated = PrintPlainCaptions.ApplySingleLineIndents(definition, layout, PrintGroupFooterFields.Rewrite(definition, layout, rdl));
            if (formats != null) updated = formats.TextElements.Rewrite(definition, layout, updated);
            updated = PrintCrossTabFormats.Rewrite(definition, layout, updated);
            updated = PrintSectionPageBreaks.Rewrite(definition, PrintRunningTotals.Apply(definition, updated), footers, scope, layout);
            updated = PrintChartText.Apply(layout, updated);
            return decorations.Mark(layout, formats?.ApplyImageLinks(layout, updated) ?? updated);
        }

        main = PrintBlankSections.RepeatEmptyPageHeader(report, Rewrite(report, main, "Report"));
        Visit(report, "Report");
        void Visit(ReportDefinition parent, string scope)
        {
            foreach (var placements in parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
                .Where(s => s.Report != null).GroupBy(s => s.SubreportName, StringComparer.Ordinal))
            {
                var placement = placements.First();
                var name = RdlConverter.SubreportRdlName(scope + "_", placement.SubreportName);
                if (!children.TryGetValue(name, out var rdl)) continue;
                // All placements with this name share one child definition.
                if (placements.All(p => p.Bounds.Width == placement.Bounds.Width))
                    rdl = PrintGroupFooterFields.FitNarrowFooter(placement, rdl);
                children[name] = Rewrite(placement.Report!, rdl, name);
                Visit(placement.Report!, name);
            }
        }
    }

    private static async Task<(Report, GroupDrawingPrint?, PrintVariables?, PrintDrilldowns?, Func<Task<Report>>?, PrintRunningTotals?)> LoadAsync(ReportDefinition report, RuntimeOverrides overrides, string tempDir,
        List<string> warnings, HashSet<string> missingData, IReadOnlySet<string> rangeNames, PrintConditionalFormats.Plan? formats, PrintClock printClock, ReportLayout? layout, IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, PrintObjectFlow flow, PrintVisibleRecords visibleRecords, PrintCaptionDecorations decorations, PrintSubreportContinuation continuation, PrintSubreportEdges edges, PrintLinePatterns patterns, PrintCrossTabSheets sheets, SubreportCompilation compilation, Action<string> recordError)
    {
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
        var scopes = layout == null ? null : PrintData.Scopes(printModel, layout, overrides);
        if (scopes != null)
            foreach (var (definition, scope) in scopes)
            {
                PrintCrossTabFormats.Bind(definition, scope.Layout, scope.Tables);
                PrintNumberSpacing.Apply(definition, scope.Layout);
            }
        PrintParameters.RewriteSubreportOptionalParameters(printModel, overrides, rangeNames);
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
        foreach (var child in PrintData.Descendants(printModel).Select(s => s.Report).OfType<ReportDefinition>().Distinct())
            PrintRunningTotalNames.Bind(child, PrintRunningTotalNames.Choose(child));
        using (var footers = new PrintReportFooterBreaks(printModel, definition => scopes?.GetValueOrDefault(definition).Layout))
        {
            using (var fields = new PrintFormulaPlacements())
            {
                if (scopes != null)
                    foreach (var (definition, scope) in scopes)
                        fields.Mark(definition, scope.Layout, ref formats);
                patterns.Mark(printModel);
                (mainRdl, subreportRdls) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(printModel, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
                edges.RetainSideColumns(printModel, layout, subreportRdls);
            }
            ApplyLayout(printModel, ref mainRdl, subreportRdls, definition => scopes?.GetValueOrDefault(definition).Layout, formats, decorations, footers);
            mainRdl = sheets.Mark(mainRdl);
            // Child matrices share the final parent pages. Tag their cells before
            // the parent runs so the split uses the child's actual page position.
            foreach (string name in subreportRdls.Keys.ToList())
                subreportRdls[name] = sheets.Mark(subreportRdls[name]);
            // A marked blank footer already has its own row. Count unmarked blanks
            // while the conversion markers still distinguish the two.
            SubreportCompanions.ApplyFooterRoom(printModel, subreportRdls, layout);
        }
        mainRdl = PrintFixedSubreports.Apply(printModel, layout, mainRdl, subreportRdls,
            definition => scopes?.GetValueOrDefault(definition).Layout);
        SubreportCompanions.ApplyBlankSuppression(printModel, subreportRdls);
        var keptChildren = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (placement, child, design) in PrintReportFooterBreaks.Placements(printModel, scopes?.GetValueOrDefault(printModel).Layout))
        {
            if (design?.FormatIndex == null) continue;
            var stem = RdlConverter.SubreportRdlName("Report_", placement.SubreportName);
            if (!design.KeepObjectTogether) continuation.Splitting.Add(stem);
            else if (PrintKeptSubreport.CanKeep(printModel, placement, child, design)) keptChildren.Add(stem);
        }
        var unresolvedBalances = PrintBalances.Apply(printModel, ref mainRdl, subreportRdls);
        // Crystal's Time functions in terms the engine has; the probes below run it on these too.
        mainRdl = PrintTimeFunctions.Rewrite(mainRdl);
        foreach (var name in subreportRdls.Keys.ToList()) subreportRdls[name] = PrintTimeFunctions.Rewrite(subreportRdls[name]);

        var linkedSelections = new Dictionary<string, PrintGroupSelection.Linked>(StringComparer.Ordinal);
        // A subreport's group selection and top/bottom N run over the rows its own record selection keeps.
        if (subreportData.Count > 0)
        {
            foreach (var (stem, placement) in PrintSubreportParameters.DataPlacements(printModel, mainRdl, subreportRdls, subreportData, companions, parms))
            {
                var child = placement.Report!;
                var supplied = placement.ParameterValueOverrides;
                var childValues = overrides.Parameters;
                System.Collections.IDictionary? staticValues = null;
                if (supplied.Count > 0)
                {
                    childValues = new(overrides.Parameters, StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in supplied) childValues[pair.Key] = pair.Value;
                    // Linked parameters can vary for each parent row. Probe the child filter
                    // once only when every parameter has an explicit value for this placement.
                    if (child.Fields.OfType<ParameterField>().All(p => supplied.ContainsKey(p.Name)))
                        staticValues = ParameterCoercion.Coerce(child, supplied).Values;
                }
                var childLayout = scopes?.GetValueOrDefault(child).Layout;
                var sections = childLayout == null ? null : formats?.GroupSections.GetValueOrDefault(childLayout);
                var readPass = childLayout == null ? null : reading?.GetValueOrDefault(childLayout);
                if (subreportData[stem].HasErrors || readPass != null || staticValues == null && (sections != null || PrintCrossTabFormats.NeedsOrder(childLayout) ||
                    !string.IsNullOrWhiteSpace(child.GroupSelectionFormula)) && child.Fields.OfType<ParameterField>().Any())
                {
                    linkedSelections[stem] = new(child, subreportRdls[stem], subreportData[stem], childValues, printClock, childLayout, sections, readPass, recordError);
                    continue;
                }
                subreportData[stem] = await PrintGroupSelection.PrepareRowsAsync(child, subreportRdls[stem], subreportData[stem], staticValues, childValues, printClock, childLayout, sections);
            }
        }

        await PrintBlankSections.BindAsync(blankSections, rootData, subreportData, mainRdl, subreportRdls, parms, tempDir, linkedSelections);
        var printRdl = mainRdl;
        var printSubreports = subreportRdls.Count > 0 ? new Dictionary<string, string>(subreportRdls, StringComparer.Ordinal) : null;
        formats?.RewriteRdl(ref printRdl, printSubreports);
        var drilldowns = PrintDrilldowns.Mark(printModel, layout, ref printRdl);
        string? hideFooter = PrintPageFooter.Apply(printModel, ref printRdl);
        var drawings = GroupDrawingPrint.Mark(printModel, ref printRdl, rootData?.Rows.Count > 0, printSubreports, formats?.Cells, hideFooter);

        var rangeParameters = rangeNames.Count == 0 ? null : overrides.Parameters.Where(p => rangeNames.Contains(p.Key))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        var variables = PrintVariables.Mark(printModel, layout, ref printRdl, printSubreports, formats, warnings, reading, drilldowns, rangeParameters);

        formats?.ApplyLineLimits(ref printRdl, printSubreports);
        foreach (var (stem, name) in unresolvedBalances)
            if (variables?.Evaluates(stem, name) != true)
            {
                string warning = $"@{name}: print preview could not resolve the evaluation order for this running variable.";
                if (!warnings.Contains(warning)) warnings.Add(warning);
            }

        DataTable? rows = null;
        if (rootData != null)
        {
            var sections = layout == null ? null : formats?.GroupSections.GetValueOrDefault(layout);
            rows = await PrintGroupSelection.PrepareRowsAsync(report, mainRdl, rootData, parms, overrides.Parameters, printClock, layout, sections);
            if (runningTotals != null)
            {
                rows = await runningTotals.ApplyAsync(report, mainRdl, rows, parms, overrides.Parameters, printClock, warnings);
                printRdl = runningTotals.Rewrite(printRdl);
            }
        }

        if (patterns.NeedsRewrite)
        {
            printRdl = patterns.Rewrite(printRdl);
            var children = printSubreports ?? subreportRdls;
            foreach (var name in children.Keys.ToList()) children[name] = patterns.Rewrite(children[name]);
        }
        // The formats, drawings and variables above transpile formulas of their own.
        printRdl = PrintTimeFunctions.Rewrite(printRdl);
        var printed = printSubreports ?? subreportRdls;
        foreach (var name in printed.Keys.ToList()) printed[name] = PrintTimeFunctions.Rewrite(printed[name]);
        edges.Mark(printModel, ref printRdl, printed);

        var initial = await Load(true);
        if (visibleRecords.NeedsNaturalPages)
        {
            // A kept group moves when it does not fit naturally. Crystal can still split it
            // at its first numerical cutoff; the renderer otherwise retries the whole group.
            visibleRecords.BeginNaturalPages();
            using (initial)
            using (await initial.BuildPages()) { }
            visibleRecords.EndNaturalPages();
            initial = await Load(true);
            bool unsettled = false;
            while (visibleRecords.NeedsPhysicalKeepPass)
            {
                visibleRecords.BeginPhysicalKeepPass();
                using (initial)
                using (await initial.BuildPages()) { }
                bool changed = visibleRecords.EndPhysicalKeepPass();
                initial = await Load(true);
                if (!changed) { unsettled = false; break; }
                unsettled = true;
            }
            if (unsettled) warnings.Add("Keep Group Together did not settle after 64 pagination passes under the visible-record limit.");
        }
        if (!flow.NeedsMeasurement) return (initial, drawings, variables, drilldowns, null, runningTotals);
        using (initial)
        using (var metrics = new PrintLineLimits(initial))
        using (var pages = await initial.BuildPages())
        {
            continuation.Complete(pages);
            runningTotals?.ReadMarks(pages);
            variables?.Apply(pages, printClock, warnings, flow, metrics, measuring: true);
            flow.Measure(pages, metrics);
        }
        return (await Load(false), drawings, variables, drilldowns, () => Load(false), runningTotals);

        async Task<Report> Load(bool measure)
        {
            // Earlier passes can measure a child that is hidden on the final page.
            missingData.Clear();
            foreach (var (name, rdl) in printSubreports ?? subreportRdls)
            {
                string childRdl = HtmlFontSize.Rewrite(flow.Rewrite(name, visibleRecords.ApplyGroupLayout(name, rdl), measure));
                if (keptChildren.Contains(name) && subreportData.TryGetValue(name, out var data) && data.Rows.Count > 0)
                    childRdl = PrintKeptSubreport.Apply(childRdl);
                File.WriteAllText(Path.Combine(tempDir, name + ".rdl"), childRdl);
            }

            // The continuation's markers go on last, so they are the first read after pagination.
            string main = HtmlFontSize.Rewrite(continuation.Rewrite(flow.Rewrite("Report", visibleRecords.ApplyGroupLayout("Report", printRdl), measure)));
            var engineReport = await compilation.ParseAsync(main, tempDir, (printSubreports ?? subreportRdls).Keys);
            continuation.Attach(engineReport);
            if (rows != null) await engineReport.DataSets["DataSet1"].SetData(rows);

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
                    if (e.Report.DataSets?[RdlConverter.RowSentinelDataSetName] is { } sentinel)
                        sentinel.SetData(SentinelRow(++instance)).GetAwaiter().GetResult();
                    if (e.Report.Description is not string stem) return;
                    if (missingByStem.TryGetValue(stem, out var message)) missingData.Add(message);
                    if (subreportData.TryGetValue(stem, out var table)
                        && e.Report.DataSets?["DataSet1"] is { } dataSet)
                    {
                        if (linkedSelections.TryGetValue(stem, out var selection))
                            table = selection.RowsAsync(e.Report, instance).GetAwaiter().GetResult();
                        dataSet.SetData(table).GetAwaiter().GetResult();
                    }
                };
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
