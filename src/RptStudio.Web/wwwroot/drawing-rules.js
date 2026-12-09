// The engine refuses, as SP40 does, a size that leaves a drawing with no width and no height, a size
// that gives a line both a width and a height, and a width for a line that ends in another section.
// A drawing that a file already stores that way can still move. The Visual Studio inspector and
// ReportDocument.SaveDesign apply the same rules with the same messages.
export function drawingRefusal(obj, bounds) {
  if (obj.kind !== "Line" && obj.kind !== "Box") return "";
  if (bounds.width === obj.bounds.width && bounds.height === obj.bounds.height) return "";
  if (bounds.width === 0 && bounds.height === 0) return "Give the drawing a nonzero width or height.";
  if (obj.kind !== "Line" || bounds.width === 0 || (bounds.height === 0 && !obj.verticalBoundsReadOnly)) return "";
  const straight = "Only vertical or horizontal lines are supported. ";
  if (!obj.verticalBoundsReadOnly) return straight + "Give the line a width of 0 or a height of 0.";
  // A line with a width moves its end back before its size changes, as its end move names; a vertical
  // line keeps its width of 0.
  if (obj.bounds.width !== 0) return straight + "A horizontal line ends in its own section, level with its start.";
  return straight + "A line that ends in another section must have a width of 0.";
}
