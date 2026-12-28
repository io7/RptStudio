// Adapted from Majorsilence.Crystal.RptEngine v0.5.0 under the MIT license.
// Copyright (c) 2026 Peter Gill. See PRINTING-LICENSES.txt.
using RptStudio.Core;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The same markers must survive the measurement, group keep and final passes of one print.
// Construct and dispose on the calling path so the engine sees the matching async-local callbacks.
internal sealed class PrintPagination(PageLayout paper, PrintClock clock, List<string> warnings) : IDisposable
{
    internal delegate Task<Report> LoadReport(bool measure);
    internal sealed record Plan(LoadReport Load, GroupDrawingPrint? Drawings, PrintVariables? Variables,
        PrintDrilldowns? Drilldowns, PrintRunningTotals? RunningTotals);

    internal PrintObjectFlow Flow { get; } = new();
    internal PrintVisibleRecords VisibleRecords { get; } = new();
    internal PrintCaptionDecorations Decorations { get; } = new();
    internal PrintSubreportContinuation Continuation { get; } = new();
    internal PrintPageFooterRecords FooterRecords { get; } = new();
    internal PrintSubreportEdges Edges { get; } = new(paper);
    internal PrintLinePatterns Patterns { get; } = new();
    internal PrintCrossTabSheets Sheets { get; } = new(paper);
    internal PrintPageBreakOffsets PageBreaks { get; } = new(paper);
    internal PrintPaintOrder PaintOrder { get; } = new(paper);

    public void Dispose()
    {
        Continuation.Dispose();
        VisibleRecords.Dispose();
        Flow.Dispose();
    }

    // A group may move again after an earlier group is kept together. Start with its
    // natural page, then replay only while a physical break still moves.
    private async Task<Report> PlaceGroupsAsync(LoadReport load)
    {
        var initial = await load(measure: true);
        if (VisibleRecords.NeedsNaturalPages)
        {
            // A kept group moves when it does not fit naturally. Crystal can still split it
            // at its first numerical cutoff; the renderer otherwise retries the whole group.
            VisibleRecords.BeginNaturalPages();
            using (initial)
            using (await SubreportMessages.BuildAsync(initial)) { }
            VisibleRecords.EndNaturalPages();
            initial = await load(measure: true);
            bool unsettled = false;
            while (VisibleRecords.NeedsPhysicalKeepPass)
            {
                VisibleRecords.BeginPhysicalKeepPass();
                using (initial)
                using (await SubreportMessages.BuildAsync(initial)) { }
                bool changed = VisibleRecords.EndPhysicalKeepPass();
                initial = await load(measure: true);
                if (!changed) { unsettled = false; break; }
                unsettled = true;
            }
            if (unsettled) warnings.Add("Keep Group Together did not settle after 64 pagination passes.");
        }
        return initial;
    }

    private async Task MeasureAsync(Report initial, Plan plan, PrintObjectLooks? looks)
    {
        using (initial)
        using (var metrics = new PrintLineLimits(initial))
        using (var pages = await SubreportMessages.BuildAsync(initial))
        {
            Continuation.Complete(pages);
            FooterRecords.Complete(pages);
            plan.Drawings?.ReadCellMarks(pages);
            looks?.ReadMarks(pages);
            PaintOrder.ReadMarks(pages);
            PageBreaks.ReadMarks(pages);
            Edges.ReadMarks(pages);
            plan.RunningTotals?.ReadMarks(pages);
            var pageEndAmounts = plan.RunningTotals?.ApplyPages(pages);
            plan.Variables?.Apply(pages, clock, warnings, Flow, metrics, measuring: true, pageEndAmounts: pageEndAmounts, looks: looks);
            Flow.Measure(pages, metrics);
        }
    }

    private bool CanSkipPageEdits(Plan plan, PrintConditionalFormats.Plan? formats, PrintFontSize? fontSizes) =>
        plan.Drawings is null && plan.Variables is null && plan.Drilldowns is null &&
        plan.RunningTotals?.HasPageFooters != true && fontSizes?.HasJustifiedFields != true &&
        formats?.HasDynamicGeometry != true && formats?.Looks.Active != true &&
        !Decorations.HasCaptions && !Continuation.Active && !FooterRecords.Active && !Edges.Active && !Sheets.Active && !PageBreaks.Active && !PaintOrder.Active;

    internal async Task<IReadOnlyList<SubreportLink>> RenderAsync(Plan plan, MemoryStreamGen output,
        PrintConditionalFormats.Plan? formats, PrintFontSize? fontSizes, PrintConditionalFormats.Plan? recordErrors)
    {
        recordErrors ??= formats;
        var looks = formats is { Looks.Active: true } ? formats.Looks : null;
        var first = await PlaceGroupsAsync(plan.Load);
        bool measured = Flow.NeedsMeasurement;
        if (measured)
        {
            await MeasureAsync(first, plan, looks);
            first = await plan.Load(measure: false);
        }

        for (int pass = 0; ; pass++)
        {
            using var result = pass == 0 ? first : await plan.Load(measure: false);
            VisibleRecords.Reset();
            using var lineLimits = looks != null || formats?.HasLineLimits == true || Flow.NeedsMeasurement && plan.Variables != null
                ? new PrintLineLimits(result) : null;
            // Even sheets with no custom objects need the printable area when painted.
            using var pages = await SubreportMessages.BuildAsync(result);
            if (recordErrors?.HasRecordErrors != true && CanSkipPageEdits(plan, formats, fontSizes))
            {
                await PdfCulture.Write(() => Edges.Render(result, output, pages));
                return [];
            }

            // First the continuation: its copies of the parent's page header and footer keep the running totals' marks,
            // so a copied page footer total gets its own page's value. Read the temporary
            // tooltip marks in reverse order before applying variable formats.
            Continuation.Complete(pages);
            FooterRecords.Complete(pages);
            plan.Drawings?.ReadCellMarks(pages);
            looks?.ReadMarks(pages);
            PaintOrder.ReadMarks(pages);
            PageBreaks.ReadMarks(pages);
            Edges.ReadMarks(pages);
            plan.RunningTotals?.ReadMarks(pages);
            plan.Variables?.ReadBandMarks(pages);
            Flow.BindPieces(pages);
            recordErrors?.CheckRecordErrors(pages);
            var shadows = formats?.ApplyGeometry(pages);
            if (fontSizes?.HasJustifiedFields == true) fontSizes.Justify(pages);
            PageBreaks.Apply(pages, Edges);
            plan.Drawings?.Extend(pages, PaintOrder);
            // Set page-footer running totals before print-time variables so variable-driven
            // display strings, formats, suppression and embedded runs are not overwritten.
            var pageEndAmounts = plan.RunningTotals?.ApplyPages(pages);
            plan.Variables?.Apply(pages, clock, warnings, Flow, lineLimits, edges: Edges, paintOrder: PaintOrder,
                pageEndAmounts: pageEndAmounts, looks: looks);
            // Suppress If Duplicated starts over on a new page. A newly visible field can
            // move the next page break, so use the final page assignments to settle the layout.
            if (measured && Flow.Replan())
            {
                if (pass < 7) continue;
                warnings.Add("Conditional object visibility did not settle after eight pagination passes.");
            }
            if (shadows != null)
                foreach (var (page, item) in shadows) PrintConditionalFormats.Plan.InsertDropShadow(page, item, Edges, PaintOrder);
            Sheets.Split(pages);
            PaintOrder.Apply(pages, Edges);
            PrintDrawingStrokes.Apply(pages, PaintOrder, Edges);
            if (looks != null) await looks.Apply(pages, lineLimits!, Edges, PaintOrder);
            var links = plan.Drilldowns?.Read(pages, clock.StartedAt) ?? [];
            if (Decorations.HasCaptions) await Decorations.Apply(result, pages, Edges, looks);
            await PdfCulture.Write(() => Edges.Render(result, output, pages, looks));
            return links;
        }
    }
}
