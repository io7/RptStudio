// Match ReportDocument.SaveDesign. Moving a stored or pending line never needs a new opt-in.
export function drawingRefusal(obj, bounds, extended = false, current = obj.bounds, style = obj.drawingStyle) {
  if (obj.kind !== "Line" && obj.kind !== "Box") return "";
  if (bounds.width === current.width && bounds.height === current.height) return "";
  const patterns = "Choose Single, Dashed or Dotted for a diagonal line.";
  const supported = [1, 3, 4].includes(style?.pattern);
  if (bounds.width === obj.bounds.width && bounds.height === obj.bounds.height) {
    // Returning a temporarily straightened line to its saved size also restores the diagonal.
    // A pending double stroke on the straight line cannot be carried over.
    return obj.isDiagonal && style !== obj.drawingStyle && !supported ? patterns : "";
  }
  if (bounds.width === 0 && bounds.height === 0) return "Give the drawing a nonzero width or height.";
  if (obj.kind !== "Line" || bounds.width === 0 || (bounds.height === 0 && !obj.verticalBoundsReadOnly)) return "";
  const straight = "Only vertical or horizontal lines are supported. ";
  if (!obj.verticalBoundsReadOnly) {
    if (!extended) return straight + "Give the line a width of 0 or a height of 0.";
    if (bounds.width < 0 || bounds.height < 0) return "Draw the line from top left to bottom right. Upward diagonals are not supported.";
    if (!obj.canDrawDiagonal) return "This line cannot be made diagonal. Insert a new diagonal in the same section.";
    return supported ? "" : patterns;
  }
  // A line with a width moves its end back before its size changes, as its end move names; a vertical
  // line keeps its width of 0.
  if (obj.bounds.width !== 0) return straight + "A horizontal line ends in its own section, level with its start.";
  return straight + "A line that ends in another section must have a width of 0.";
}
