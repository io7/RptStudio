using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Core;

// One index per report or embedded report. A placement from the general parser can
// identify at most one native control, and only that control can receive its edits.
internal sealed class LayoutControlIndex
{
    private readonly IReadOnlyDictionary<ShapeObject, (int Record, bool CanMove, bool Own)> shapes;
    private readonly Dictionary<int, ControlRecord> drawingRecords;
    private readonly ILookup<(int Section, string Kind, ObjectBounds Bounds), ControlRecord> available;
    private readonly HashSet<ControlRecord> used = [];
    private readonly ILookup<int, ControlRecord> graphics;
    private readonly ILookup<(int Section, string Kind, int Left, int Top), ControlRecord> graphicPositions;
    private readonly Dictionary<ControlRecord, ReportObject> graphicSources = [];

    internal LayoutControlIndex(IReadOnlyList<ControlRecord> controls,
        IReadOnlyDictionary<ShapeObject, (int Record, bool CanMove, bool Own)> shapes)
    {
        this.shapes = shapes;
        drawingRecords = controls.Where(c => c.Kind is "Box" or "Line").ToDictionary(c => c.Start);
        // Own-section drawings take their layout bounds from their endpoint. Resolve it before indexing.
        foreach (var bound in shapes.Values)
            if (drawingRecords.TryGetValue(bound.Record, out var drawing)) drawing.EndsInOwnSection = bound.Own;
        available = controls.Where(c => c.GridId is null).ToLookup(c => (c.Section, c.Kind, c.LayoutBounds));
        graphics = controls.Where(c => c.Kind is "Chart" or "Picture" or "BLOB field" or "Map").ToLookup(c => c.Section);
        graphicPositions = graphics.SelectMany(group => group)
            .ToLookup(c => (c.Section, c.Kind, c.Bounds.Left, c.Bounds.Top));
    }

    // The parser can omit the name or size of a picture. If a native wrapper exists at
    // that position, emit the wrappers in drawing order later, even if the match is ambiguous.
    internal bool DeferGraphic(ReportObject obj, int section, string kind)
    {
        if (obj is not (ChartObject or ImageObject)) return false;
        var placed = graphicPositions[(section, kind, obj.Bounds.Left, obj.Bounds.Top)].ToArray();
        if (placed.Length == 0) return false;
        var matching = placed.Where(c => c.Name == obj.Name).Take(2).ToArray();
        if (matching.Length == 1) graphicSources[matching[0]] = obj;
        else if (placed.Length == 1) graphicSources[placed[0]] = obj;
        return true;
    }

    internal ReportObject? GraphicSource(ControlRecord control) => graphicSources.GetValueOrDefault(control);

    internal IEnumerable<ControlRecord> RemainingGraphics(int section) =>
        graphics[section].Where(c => !used.Contains(c));

    internal (ControlRecord? Control, string DisplayName) Match(ReportObject obj, int section, string kind)
    {
        var candidates = available[(section, kind, obj.Bounds)].AsEnumerable();
        if (obj is TextObject) candidates = candidates.Concat(available[(section, "Field heading", obj.Bounds)]);
        var matches = candidates.Where(c => !used.Contains(c) && c.Name == obj.Name).Take(2).ToArray();
        if (matches.Length == 0)
            matches = candidates.Where(c => !used.Contains(c) && (obj.Name.Length == 0 || c.Name.Length == 0)).Take(2).ToArray();

        var control = matches.Length == 1 ? matches[0] : null;
        if (obj is ShapeObject drawing && shapes.TryGetValue(drawing, out var placement) &&
            drawingRecords.TryGetValue(placement.Record, out var native) && !used.Contains(native) &&
            native.Section == section && native.Kind == kind && native.LayoutBounds == obj.Bounds &&
            (obj.Name.Length == 0 || obj.Name == native.Name) && native.ObjectName?.Value.Length > 0 &&
            candidates.Count(c => string.Equals(c.Name, native.Name, StringComparison.OrdinalIgnoreCase)) == 1)
            control = native;
        if (control is not null) used.Add(control);

        // An ambiguous placement may still have a label. Never infer an edit target from it.
        string name = obj.Name;
        if (name.Length == 0 && matches.Length > 1 && candidates.Select(c => c.Name).Distinct().Take(2).Count() == 1)
            name = matches[0].Name;
        return (control, name);
    }
}
