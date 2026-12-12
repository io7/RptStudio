using System.Runtime.CompilerServices;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;

namespace RptStudio.Core;

internal static class NativeShapeModel
{
    private sealed record Placement(int Section, int Record, bool Box, ObjectBounds? Bounds, NativeShapeGeometry? Geometry, bool NoPattern = false);

    // The lines a print binds whose kind word is 1 and whose tail names a later section. SP40
    // reads such a line as horizontal and ends it at its top, whatever its tail says
    // (NativeShapeGeometry.WriteKind): it prints a group guide of GroupDrawings.rpt as a point
    // and nothing of it on the pages after (the reviews of PR #141 at 676fdb5 and f229c79:
    // F1__long, S0-main-x60, S2-head-x60 and S2-main-x60). The group drawing print keeps main's
    // print of it: drawn to that section where both print on one page in a layout main extends,
    // and at its local size everywhere else (backlog R-045 (a)).
    private static readonly ConditionalWeakTable<ShapeObject, object> endsAtItsTopInSap = new();
    // The lines a print binds whose border record gives them no pattern (style 0): all four edges 0,
    // so NativeDrawingStyle.LinePattern reads 0. SP40 prints nothing for such a line, upright, level or
    // diagonal (the review of PR #141 at 4b0d128, verify-print-vs-main-and-sap-1/style0-readbacks.txt
    // and sp40-ras-edits-all-strokes.txt). The parser drops a border record whose edges are all 0, so
    // the print model cannot tell such a line from one with no record, which prints solid.
    private static readonly ConditionalWeakTable<ShapeObject, object> noStrokeInSap = new();
    // Two positive dimensions alone do not identify a diagonal. Only a bound word-0
    // line uses its stored width and the tail bottom together (R-042 V1..V7).
    private static readonly ConditionalWeakTable<ShapeObject, object> diagonals = new();
    private static readonly object Marked = new();

    internal static bool IsDiagonalInSap(ShapeObject shape) => diagonals.TryGetValue(shape, out _);

    internal static bool EndsAtItsTopInSap(ShapeObject shape) => endsAtItsTopInSap.TryGetValue(shape, out _);

    internal static bool HasNoStrokeInSap(ShapeObject shape) => noStrokeInSap.TryGetValue(shape, out _);

    // A print that copies a bound drawing keeps how SP40 reads it.
    internal static void CopyPrintReading(ShapeObject source, ShapeObject copy)
    {
        if (EndsAtItsTopInSap(source)) endsAtItsTopInSap.AddOrUpdate(copy, Marked);
        if (HasNoStrokeInSap(source)) noStrokeInSap.AddOrUpdate(copy, Marked);
        if (IsDiagonalInSap(source)) diagonals.AddOrUpdate(copy, Marked);
    }

    internal static Section[] PrintOrder(ReportDefinition report) =>
        report.Sections.OrderBy(s => s.Type switch
        {
            SectionType.ReportFooter => 5, SectionType.PageFooter => 6, _ => (int)s.Type
        }).ThenBy(s => s.Type == SectionType.GroupFooter ? -s.GroupLevel : s.GroupLevel).ToArray();

    // The parser adds each drawing to its physical section in wrapper order. Coincident
    // drawings can share kind and bounds, so verify that whole sequence before using the index.
    internal static Dictionary<ShapeObject, (int Record, bool CanMove, bool Own)> Apply(ReportDefinition report, Section[] display, List<TslvRecord> records,
        bool forPrint = false, bool embedded = false)
    {
        var result = new Dictionary<ShapeObject, (int, bool, bool)>();
        if (!report.Sections.Any(s => s.Objects.Any(o => o is ShapeObject)) && !records.Any(r => r.Tag == 170)) return result;
        var ordinals = display.Select((section, i) => (section, i)).ToDictionary(p => p.section, p => p.i);
        foreach (var group in ReadPlacements(records).GroupBy(p => p.Section))
        {
            if ((uint)group.Key >= report.Sections.Count) continue;
            var section = report.Sections[group.Key];
            var shapes = section.Objects.OfType<ShapeObject>().ToArray();
            var source = group.ToArray();
            // R-019 round3/sap/M3-RasStore and M3-Sp40Resave: the vertical
            // line ends at the same offset in the footer. Its stored size is
            // zero in both files. Restore it in memory only, without changing
            // the indices or matches of objects the section reader returned.
            if (!embedded && section.Type == SectionType.GroupHeader && report.Groups is [{ RepeatGroupHeader: false }] &&
                display.Count(s => s.Type == SectionType.GroupHeader) == 1 && display.Count(s => s.Type == SectionType.GroupFooter) == 1 &&
                !shapes.Any(s => s.Bounds is { Width: 0, Height: 0 }))
            {
                foreach (var p in source)
                {
                    if (p.Box || p.Bounds is not { Width: 0, Height: 0 } at || p.Geometry is not { Word: 0 } g ||
                        g.Right != at.Left || g.Bottom != at.Top || g.Section <= ordinals[section] || g.Section >= display.Length ||
                        display[g.Section] is not { Type: SectionType.GroupFooter } footer || footer.GroupLevel != section.GroupLevel ||
                        g.Bottom > footer.HeightTwips || forPrint && (section.Suppress || section.SuppressFormula != null ||
                            footer.Suppress || footer.SuppressFormula != null || report.DetailColumns != null) ||
                        RptParser.ReadSpanningLine(records, p.Record, at) is not { } line) continue;
                    section.Objects.Add(line);
                    Bind(line, p, section);
                }
            }
            bool inOrder = source.Length == shapes.Length && source.Zip(shapes).All(pair =>
                pair.First.Geometry != null && pair.First.Bounds == pair.Second.Bounds && pair.First.Box == (pair.Second is BoxObject));
            if (inOrder)
            {
                for (int i = 0; i < source.Length; i++) Bind(shapes[i], source[i], section);
                continue;
            }

            // An unsupported or omitted wrapper breaks the sequence. Only a unique match can
            // still be identified. Clear ambiguous wide spans decoded from a fixed tail offset.
            var byBounds = shapes.ToLookup(s => (Box: s is BoxObject, s.Bounds));
            foreach (var placed in source.Where(p => p.Bounds != null && p.Geometry != null).GroupBy(p => (p.Box, Bounds: p.Bounds!)))
            {
                var matches = byBounds[placed.Key].ToArray();
                if (matches.Length == 1 && placed.Count() == 1)
                    Bind(matches[0], placed.First(), section);
                else if (placed.Any(p => p.Geometry!.RightSize == 4 || p.Geometry!.BottomSize == 4))
                    foreach (var ambiguous in matches)
                    {
                        ambiguous.EndSection = null;
                        ambiguous.EndBottomTwips = 0;
                    }
            }
        }
        return result;

        void Bind(ShapeObject shape, Placement placement, Section start)
        {
            int own = ordinals[start];
            var geometry = placement.Geometry!;
            int target = geometry.Section;
            shape.EndSection = target > own && target < display.Length ? display[target] : null;
            shape.EndBottomTwips = shape.EndSection != null ? geometry.Bottom : 0;
            if (target == own && geometry.OwnSectionBounds(placement.Bounds!.Left, placement.Bounds.Top, placement.Box) is { } read)
                shape.Bounds = read;
            // SP40 prints a box that ends in a later section from its top to its end, whatever its stored
            // height. RAS and SP40 store height 0 when the end bottom lies level with the top (R-019
            // round 3, M3-RasStore and M3-Sp40Resave: BZero). Give that box the rest
            // of its own section. Keep a line's original size until the printer can
            // locate both endpoints. Adding height here could turn a level word-1
            // line into a vertical stroke (review of 676fdb5, F1).
            // size until the printer finds its footer and lays out each page.
            else if (forPrint && shape.EndSection != null && shape.Bounds.Height == 0 && placement.Box)
                shape.Bounds = shape.Bounds with { Height = Math.Max(1, start.HeightTwips - shape.Bounds.Top) };
            if (forPrint && !placement.Box && geometry.Word == 1 && shape.EndSection != null)
                endsAtItsTopInSap.AddOrUpdate(shape, Marked);
            else if (forPrint)
                endsAtItsTopInSap.Remove(shape);
            bool wideLine = !placement.Box && geometry.Word == 0 && shape.Bounds.Width > 0;
            if (forPrint && wideLine && (target == own && shape.Bounds.Height > 0 || shape.EndSection != null))
                diagonals.AddOrUpdate(shape, Marked);
            else if (forPrint)
                diagonals.Remove(shape);
            // V7f has a visible style but names a section before the start. Its saved
            // copies retain that record and none of the three prints has a stroke.
            if (forPrint && (placement.NoPattern || wideLine && shape.Bounds.Height > 0 && target >= 0 && target < own))
                noStrokeInSap.AddOrUpdate(shape, Marked);
            else if (forPrint)
                noStrokeInSap.Remove(shape);
            result.Add(shape, (placement.Record, target >= own && target < display.Length, target == own));
        }
    }

    // ParseResult exposes the main Contents records directly; child models do not expose
    // their chunks. Open only the placed child scopes that actually contain shapes.
    internal static void ApplyForPrint(ParseResult parsed, byte[] template)
    {
        var main = parsed.Report!;
        Apply(main, PrintOrder(main), parsed.RawChunks, forPrint: true);
        if (!Children(main).Any(s => ContainsShape(s.Report!, 1))) return;
        using var file = new MemoryStream(template, writable: false);
        using var root = RootStorage.Open(file);
        int budget = 64 * 1024 * 1024, count = 0;
        var cache = new Dictionary<string, List<TslvRecord>>(StringComparer.Ordinal);
        void Visit(ReportDefinition report, Storage parent, string scope, int depth)
        {
            if (depth > 3 || count >= 128) return;
            foreach (var placed in Children(report))
            {
                var child = placed.Report!;
                if (++count > 128) return;
                if (!ContainsShape(child, depth)) continue;
                string name = FormattableString.Invariant($"Subdocument {placed.SubdocumentIndex}");
                if (!parent.TryOpenStorage(name, out var storage)) continue;
                string path = scope + "/" + name;
                if (child.Sections.Any(s => s.Objects.Any(o => o is ShapeObject)))
                {
                    if (!cache.TryGetValue(path, out var records))
                    {
                        records = ReadChild(storage, template.Length, ref budget);
                        cache.Add(path, records);
                    }
                    Apply(child, PrintOrder(child), records, forPrint: true, embedded: true);
                }
                Visit(child, storage, path, depth + 1);
            }
        }
        Visit(main, root, "", 1);
    }

    private static List<TslvRecord> ReadChild(Storage child, int fileSize, ref int budget)
    {
        if (budget == 0 || !child.TryOpenStream("Contents", out var contents)) return [];
        using (contents)
        {
            if (contents.Length > fileSize || contents.Length > ReportDocument.MaxFileSize) return [];
            byte[] encoded = new byte[(int)contents.Length];
            contents.ReadExactly(encoded);
            if (!ContentsCodec.SupportsHeader(encoded)) return [];
            try
            {
                byte[] payload = ContentsCodec.Decode(encoded, ref budget);
                TextRecord.ValidateFrames(payload);
                return TslvReader.ReadAll(payload);
            }
            catch (InvalidDataException)
            {
                // The upstream parser can recover part of an unsupported or damaged child.
                // Keep that model when a bounded, complete native stream cannot be verified.
                return [];
            }
        }
    }

    private static IEnumerable<SubreportObject> Children(ReportDefinition report) =>
        report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Report != null);

    private static bool ContainsShape(ReportDefinition report, int depth) =>
        report.Sections.Any(s => s.Objects.Any(o => o is ShapeObject)) ||
        depth < 3 && Children(report).Any(s => ContainsShape(s.Report!, depth + 1));

    private static IEnumerable<Placement> ReadPlacements(List<TslvRecord> records)
    {
        int section = -1;
        bool inSection = false;
        for (int i = 0; i + 1 < records.Count; i++)
        {
            var r = records[i];
            if (TslvRecord.IsSectionStart(r.Tag)) { section++; inSection = true; }
            if (TslvRecord.IsSectionEnd(r.Tag)) inSection = false;
            if (!inSection || r.Tag is not (170 or 172)) continue;
            var position = records[i + 1];
            var geometry = NativeShapeGeometry.Read(r);
            // Count every wrapper. An unknown origin or geometry must prevent an ordinal match.
            ObjectBounds? bounds = position.Tag == 190 && position.Data.Length == 4 && position.Data[0] < 128 &&
                position.Data[2] < 128 && geometry != null
                ? new(position.ReadInt16BE(0), position.ReadInt16BE(2), Math.Abs(geometry.SignedWidth), Math.Abs(geometry.SignedHeight)) : null;
            yield return new(section, i, r.Tag == 172, bounds, geometry, r.Tag == 170 && HasNoPattern(records, i));
        }
    }

    // A line's one border record (tag 237), read as the parser reads it (its tag-236 child of at least 22
    // bytes), with the four edges 0. A record with the right or bottom edge set is not one NativeDrawingStyle
    // reads, so it is left as main prints it.
    private static bool HasNoPattern(List<TslvRecord> records, int wrapper)
    {
        TslvRecord? border = null;
        for (int k = wrapper + 1; k < records.Count && records[k].Tag != records[wrapper].Tag + 1; k++)
        {
            if (records[k].Tag != 237) continue;
            if (border != null) return false;
            border = records[k];
        }
        if (border?.ParseChildren().FirstOrDefault(c => c.Tag == 236 && c.Data.Length >= 22)?.Data is not { } edges) return false;
        return edges[1] == 0 && edges[3] == 0 && NativeDrawingStyle.LinePattern(edges[0], edges[2]) == 0;
    }
}
