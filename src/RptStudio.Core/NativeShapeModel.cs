using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;

namespace RptStudio.Core;

internal static class NativeShapeModel
{
    private sealed record Placement(int Section, bool Box, ObjectBounds Bounds, NativeShapeGeometry Geometry);

    internal static Section[] PrintOrder(ReportDefinition report) =>
        report.Sections.OrderBy(s => s.Type switch
        {
            SectionType.ReportFooter => 5, SectionType.PageFooter => 6, _ => (int)s.Type
        }).ThenBy(s => s.Type == SectionType.GroupFooter ? -s.GroupLevel : s.GroupLevel).ToArray();

    // Parser shapes often have no name. Match only a unique native and model object of
    // the same kind and bounds in the same physical section. Endpoint indexes instead use
    // print order, which puts page/report footers after the last details and group footer.
    internal static HashSet<ShapeObject> Apply(ReportDefinition report, Section[] display, List<TslvRecord> records)
    {
        var shapes = report.Sections.SelectMany((s, i) => s.Objects.OfType<ShapeObject>()
            .Select(o => (Section: i, Box: o is BoxObject, o.Bounds, Object: o)))
            .ToLookup(p => (p.Section, p.Box, p.Bounds), p => p.Object);
        var supported = new HashSet<ShapeObject>();
        if (shapes.Count == 0) return supported;
        var ordinals = display.Select((s, i) => (s, i)).ToDictionary(p => p.s, p => p.i);
        foreach (var group in ReadPlacements(records).GroupBy(p => (p.Section, p.Box, p.Bounds)))
        {
            var matches = shapes[group.Key];
            if (group.Count() != 1 || matches.Count() != 1)
            {
                // A fixed-tail read can produce a plausible but unrelated index when either
                // coordinate is wide. Avoid showing or printing that unverified span.
                if (group.Any(p => p.Geometry.RightSize == 4 || p.Geometry.BottomSize == 4))
                    foreach (var ambiguous in matches)
                    {
                        ambiguous.EndSection = null;
                        ambiguous.EndBottomTwips = 0;
                    }
                continue;
            }
            var shape = matches.First();
            var geometry = group.First().Geometry;
            int own = ordinals[report.Sections[group.Key.Section]];
            int target = geometry.Section;
            shape.EndSection = target > own && target < display.Length ? display[target] : null;
            shape.EndBottomTwips = shape.EndSection != null ? geometry.Bottom : 0;
            if (target >= own && target < display.Length) supported.Add(shape);
        }
        return supported;
    }

    // ParseResult exposes the main Contents records directly; child models do not expose
    // their chunks. Open only the placed child scopes that actually contain shapes.
    internal static void ApplyForPrint(ParseResult parsed, byte[] template)
    {
        var main = parsed.Report!;
        Apply(main, PrintOrder(main), parsed.RawChunks);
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
                    Apply(child, PrintOrder(child), records);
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
            if (!inSection || r.Tag is not (170 or 172) || NativeShapeGeometry.Read(r) is not { } geometry) continue;
            var position = records[i + 1];
            // The current parser assigns positions from compact twips. A wider origin
            // cannot be identified by that geometry and is left to the original reader.
            if (position.Tag != 190 || position.Data.Length != 4 || position.Data[0] >= 128 || position.Data[2] >= 128) continue;
            yield return new(section, r.Tag == 172, new ObjectBounds(position.ReadInt16BE(0), position.ReadInt16BE(2),
                Math.Abs(geometry.SignedWidth), Math.Abs(geometry.SignedHeight)), geometry);
        }
    }
}
