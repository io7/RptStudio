// Report sheet, section bands, object shapes, spanning lines/boxes and outline rendering.
export function createReportRenderer({
  state, byId, element, clamp, authoring,
  fonts, grids, drawingStyles,
  canvasItems, outlineItems, sectionsByObject, formatTargets, parameterItems, databaseFieldItems, objectList,
  boundsOf, isDiagonal, currentText, outlineText, objectLabel, singleLine,
  select, bindPropertyMenu, textElementMenu, endTextEdit, outlineBuilders
}) {
  function sizeSheet() {
    if (!state.layout) return;
    const scroll = byId("scroll"), sheet = byId("sheet"), sizer = byId("sizer");
    const style = getComputedStyle(scroll);
    const available = scroll.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
    const zoom = byId("zoom").value;
    // Reflow the read-only archive sheet before reducing text below its normal size.
    if (state.layout.legacyArchive) sheet.style.width = (zoom === "fit" ? clamp(Math.floor(available), 240, 460) : 460) + "px";
    const scale = zoom === "fit" ? Math.min(1, available / sheet.offsetWidth) : Number(zoom);
    sheet.style.transform = "scale(" + scale + ")";
    sizer.style.width = Math.ceil(sheet.offsetWidth * scale) + "px";
    sizer.style.height = Math.ceil(sheet.offsetHeight * scale) + "px";
  }

  byId("zoom").onchange = sizeSheet;
  new ResizeObserver(sizeSheet).observe(byId("scroll"));

  function paintShape(item, obj, b, rowFill) {
    const pending = drawingStyles.get(obj.id);
    const pattern = pending?.pattern ?? obj.stroke.style;
    const fill = rowFill ?? (pending ? pending.fill : obj.background);
    const stroke = obj.stroke, ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns, "svg"), shape = document.createElementNS(ns, obj.kind === "Box" ? "rect" : "line");
    svg.setAttribute("width","100%"); svg.setAttribute("height","100%");
    if (obj.kind === "Box") {
      shape.setAttribute("width","100%"); shape.setAttribute("height","100%"); shape.setAttribute("fill", fill || "none");
    } else {
      shape.setAttribute("x1","0"); shape.setAttribute("x2", b.width ? "100%" : "0");
      const rising = stroke.rising && !stroke.endsAtTop && !isDiagonal(obj);
      shape.setAttribute("y1", rising ? "100%" : "0"); shape.setAttribute("y2", !rising && b.height ? "100%" : "0");
    }
    const hairline = isDiagonal(obj) && (pattern === 3 || pattern === 4);
    const width = hairline ? 0.65 : Math.max(0.65, (pending?.widthTwips ?? stroke.twips)/15);
    shape.setAttribute("stroke", pattern === 0 ? "none" : pending?.color ?? stroke.color ?? "black");
    shape.setAttribute("stroke-width", width);
    if (pattern === 3) shape.setAttribute("stroke-dasharray", (4 * width) + " " + (2 * width));
    if (pattern === 4) shape.setAttribute("stroke-dasharray", width + " " + (2 * width));
    if (obj.kind === "Line" && !state.preview) {
      const hit = shape.cloneNode(false);
      hit.setAttribute("stroke", "transparent"); hit.setAttribute("stroke-width", Math.max(width, 7));
      hit.removeAttribute("stroke-dasharray"); svg.append(hit);
    }
    svg.append(shape);
    if (pattern === 2) {
      const inner = shape.cloneNode(false);
      const third = width / 3, w = Math.max(1, b.width / 15), h = Math.max(1, b.height / 15);
      for (const part of [shape, inner]) part.setAttribute("stroke-width", third);
      if (obj.kind === "Box") {
        const inset = (rect, gap) => {
          rect.setAttribute("x", gap); rect.setAttribute("y", gap);
          rect.setAttribute("width", Math.max(0, w - 2 * gap)); rect.setAttribute("height", Math.max(0, h - 2 * gap));
        };
        inset(shape, third / 2); inset(inner, 2.5 * third);
        inner.setAttribute("fill", "none");
      } else {
        const dx = b.width / 15, dy = (stroke.rising ? -1 : 1) * b.height / 15;
        const length = Math.hypot(dx, dy) || 1;
        const x = -dy * third / length, y = dx * third / length;
        shape.setAttribute("transform", "translate(" + x + " " + y + ")");
        inner.setAttribute("transform", "translate(" + -x + " " + -y + ")");
      }
      svg.append(inner);
    }
    item.replaceChildren(svg); item.classList.add("drawn-shape");
  }

  // The print stands a picture's frame 1.5 pt outside the picture, on each side that has a line.
  function framePicture(item, stored, fx, rowFill) {
    const line = side => fx[side + "Line"] ?? stored?.[side.toLowerCase()] ?? "None";
    const sides = ["Left","Right","Top","Bottom"];
    const fill = rowFill ?? stored?.fill, shadow = fx.DropShadow == null ? stored?.shadow : fx.DropShadow === "true";
    if (sides.every(side => line(side) === "None") && (!fill || fill === "transparent") && !shadow) return;
    const frame = element("span", undefined, "picture-frame");
    for (const side of sides) if (line(side) !== "None") {
      frame.style["border" + side] = "1.33px " + line(side).toLowerCase() + " " + (fx.BorderColor ?? stored?.color ?? "#000000");
      frame.style[side.toLowerCase()] = "-2.67px";
    }
    if (fill) frame.style.backgroundColor = fill;
    if (shadow) frame.style.boxShadow = "4.13px 4.13px 0 #000000";
    item.classList.add("framed");
    item.prepend(frame);
  }

  // A turned object reads upwards (90 degrees) or downwards (270 degrees). Each line after a line break
  // starts a paragraph, whose first line has its own indent. A button centers what it holds, so a tall
  // object holds its text in a block of its own height.
  function placeText(item, obj, vertical) {
    const { rotation, firstIndent = 0, leftIndent = 0, rightIndent = 0 } = obj.look ?? {};
    const block = !rotation && !vertical && singleLine(obj) ? item
      : element("span", undefined, "placed" + (rotation ? " turned-" + rotation : ""));
    if (firstIndent || leftIndent || rightIndent) {
      // Along the line, which stands on end in a turned object.
      block.style.paddingInlineStart = Math.max(0, leftIndent) / 15 + "px";
      block.style.paddingInlineEnd = Math.max(0, rightIndent) / 15 + "px";
      block.style.textIndent = Math.max(firstIndent, -Math.max(0, leftIndent)) / 15 + "px";
      if (firstIndent && item.textContent.includes("\n") && !item.children.length)
        item.replaceChildren(...item.textContent.split(/\r\n?|\n/).map(text => element("div", text || "\u00a0")));
    }
    if (block === item) return;
    block.style.alignContent = {Middle:"center",Bottom:"end"}[vertical] ?? "start";
    if (rotation) {
      // The line runs along the height. A field or grid cell stays on one line.
      const oneLine = obj.kind === "Field" || obj.gridId != null || boundsOf(obj).width / 15 <= (obj.fontSize || 10) * 2;
      block.style.whiteSpace = oneLine ? "pre" : "pre-wrap";
    }
    block.append(...item.childNodes);
    item.append(block);
  }

  function renderReport() {
    const layout = state.layout;
    // A rerender replaces the item and may replace its object. Close an open caption edit
    // without applying it again to whatever the new layout puts there. Its text is already
    // in the edits, unless the host has just undone it.
    endTextEdit("drop", false);
    const tree = byId("tree"), sheet = byId("sheet"), picker = byId("object-picker");
    tree.replaceChildren(); sheet.replaceChildren(); picker.replaceChildren();
    sheet.classList.toggle("archive-sheet", !!layout.legacyArchive);
    canvasItems.clear(); outlineItems.clear(); sectionsByObject.clear(); formatTargets.clear(); parameterItems.clear(); databaseFieldItems.clear();
    objectList.length = 0;
    authoring?.reset(layout, byId("scope").value, state.preview);
    if (layout.legacyArchive) {
      sheet.append(element("h3", "Legacy Crystal report"), element("p", "This pre-Unicode archive opens for inspection. Saving a copy preserves its original format."));
      const summary = layout.legacyArchive.layout;
      if (authoring && summary && !summary.problem)
        sheet.append(element("p", "To check whether you can edit a separate copy, open the Command Palette and choose RptStudio: Create Editable Copy from Crystal Reports 8.5…"));
      if (summary) {
        const count = (n, label) => n + " " + label + (n === 1 ? "" : "s");
        const text = summary.problem || [count(summary.areas, "area"), count(summary.sections, "section"),
          count(summary.objects, "object")].join(" · ");
        sheet.append(element("p", text, "archive-layout"));
        if (!summary.problem && Array.isArray(summary.sectionList) && summary.sectionList.length > 0) {
          const sections = element("section", undefined, "archive-sections");
          const heading = element("h4", "Sections");
          heading.id = "archive-sections-heading";
          heading.style.margin = "16px 0 6px";
          sections.setAttribute("aria-labelledby", heading.id);
          const list = element("ol");
          list.style.listStyle = "none";
          list.style.padding = "0";
          list.style.margin = "0";
          list.style.fontVariantNumeric = "tabular-nums";
          for (const item of summary.sectionList) {
            const parts = [item.id];
            if (item.label) parts.push(item.label);
            parts.push(item.objects === 0 ? "Empty (0 objects)" : count(item.objects, "object"));
            if (typeof item.heightTwips === "number") parts.push(item.heightTwips + " twips");
            const row = element("li", parts.join(" · "));
            row.style.padding = "3px 0";
            row.style.overflowWrap = "anywhere";
            list.append(row);
          }
          sections.append(heading, list);
          sheet.append(sections);
        }
      }
      for (const name of layout.legacyArchive.declaredControls) {
        const declaration = {name, kind:"Declared control class"};
        const entry = element("button", name);
        entry.type = "button"; entry.onclick = () => select(declaration);
        formatTargets.set(declaration, {declaration:name});
        outlineItems.set(declaration, entry); bindPropertyMenu(entry, declaration, 0);
        tree.append(entry);
      }
      const fields = layout.legacyArchive.fields;
      if (fields) {
        const section = element("div", undefined, "archive-fields");
        section.append(element("h4", "Database fields"));
        const list = element("ul");
        for (const field of fields.database) list.append(element("li", field.source + " · " + field.type));
        section.append(list, element("h4", "Formulas"));
        if (fields.formulas == null) section.append(element("p", "The formula records use an unsupported format."));
        else if (fields.formulas.length === 0) section.append(element("p", "No stored formulas."));
        else for (const formula of fields.formulas) {
          const entry = element("details");
          entry.ontoggle = sizeSheet;
          entry.append(element("summary", "@" + formula.name + " · " + formula.type), element("pre", formula.text));
          section.append(entry);
        }
        sheet.append(section);
      }
      sizeSheet();
      return;
    }
    const width = clamp(layout.widthTwips / 15, 240, 4800);
    sheet.style.width = (width + 48) + "px";
    const ruler = element("div", undefined, "ruler");
    ruler.setAttribute("aria-hidden", "true");
    for (let inch = 0; inch * 96 < width; inch++) ruler.append(element("span", inch === 0 ? "0 in" : String(inch)));
    sheet.append(ruler);

    const bands = [], starts = [0], spanning = [];
    const reportGroups = layout.groups ?? [];
    function linkGroup(reportGroup, node, options) {
      const label = "Group by " + reportGroup.field;
      node.title = label;
      node.onclick = () => select(reportGroup, true);
      formatTargets.set(reportGroup, {group:reportGroup.id});
      bindPropertyMenu(node, reportGroup, reportGroup.headerSection);
      outlineItems.set(reportGroup, node);
      options.append(new Option(label, "group:" + reportGroup.id));
    }
    for (const [sectionIndex, section] of layout.sections.entries()) {
      const reportGroup = reportGroups.find(g => g.headerSection === sectionIndex);
      const group = element("details"), heading = element("summary", reportGroup ? section.name + " · " + reportGroup.field : section.name);
      heading.append(element("span", String(section.objects.length)));
      group.append(heading);
      group.open = section.objects.length > 0;
      tree.append(group);
      const options = element("optgroup");
      options.label = section.name;
      picker.append(options);
      formatTargets.set(section, {section:sectionIndex});
      if (reportGroup) linkGroup(reportGroup, heading, options);
      else {
        bindPropertyMenu(heading, section, sectionIndex);
        heading.title = section.name;
        heading.onclick = () => select(section, true);
        outlineItems.set(section, heading);
        options.append(new Option(section.name, "section:" + section.id));
      }
      const band = element("div", undefined, "band");
      band.dataset.section = section.name;
      bindPropertyMenu(band, section, sectionIndex);
      authoring?.band(band, sectionIndex, heading);
      const evaluated = state.rowPreview?.sections[sectionIndex];
      const hidden = evaluated?.hidden ?? section.suppressed;
      const bandBg = evaluated?.background ?? section.backColor;
      if (bandBg) band.style.backgroundColor = bandBg;
      if (!state.preview || !hidden) {
        const bandTitle = element("h3", section.name + (section.suppressed ? " (suppressed)" : ""), "bandname");
        sheet.append(bandTitle, band);
        canvasItems.set(reportGroup ?? section, bandTitle);
        bindPropertyMenu(bandTitle, section, sectionIndex);
      }
      const height = Math.max(section.heightTwips, ...section.objects.map(obj => {
        const bounds = boundsOf(obj);
        return bounds.top + (obj.stroke?.endSection > sectionIndex || obj.stroke?.endsAtTop ? 0 : bounds.height);
      }));
      const bandHeight = state.preview && hidden ? 0 : clamp(height / 15, state.preview ? 0 : 12, 6000);
      band.style.height = bandHeight + "px";
      bands.push(band);
      starts.push(starts[sectionIndex] + bandHeight);
      for (const [objectIndex, obj] of section.objects.entries()) {
        const index = objectList.push(obj) - 1;
        sectionsByObject.set(obj, section.name);
        formatTargets.set(obj, obj.formatIndex == null ? {section:sectionIndex,placement:objectIndex} : {index:obj.formatIndex});
        const entry = element("button", outlineText(obj));
        entry.type = "button";
        entry.title = obj.kind + " · " + (obj.name || "Unnamed");
        entry.setAttribute("aria-label", objectLabel(obj));
        entry.onclick = () => select(obj, true);
        outlineItems.set(obj, entry);
        group.append(entry);
        const option = element("option", objectLabel(obj));
        option.value = index;
        options.append(option);
        const value = evaluated?.objects[objectIndex];
        const item = element(state.preview ? "span" : "button", value?.text ?? currentText(obj), "item " + obj.kind.toLowerCase().replaceAll(" ", "-"));
        const show = !state.preview || !(value?.hidden ?? obj.suppressed);
        if (!state.preview) {
          item.type = "button";
          item.setAttribute("aria-label", "Select " + (obj.name || obj.kind));
          item.onclick = () => select(obj);
          authoring?.object(item, entry, obj, band, sectionIndex);
        }
        for (const control of [item,entry]) bindPropertyMenu(control, obj, sectionIndex);
        const b = boundsOf(obj);
        if (singleLine(obj)) item.classList.add("single-line");
        Object.assign(item.style, {
          left: b.left / 15 + "px", top: b.top / 15 + "px",
          width: Math.max(1, b.width / 15) + "px", height: (obj.stroke?.endsAtTop ? 1 : Math.max(1, b.height / 15)) + "px",
          fontFamily: obj.fontName || "Arial, sans-serif", fontSize: clamp(obj.fontSize || 10, 1, 400) + "pt",
          fontWeight: obj.bold ? "bold" : "normal", fontStyle: obj.italic ? "italic" : "normal",
          textDecoration: obj.underline ? "underline" : "none", textAlign: obj.alignment.toLowerCase()
        });
        if (obj.color) item.style.color = obj.color;
        const font = fonts.get(obj.id) ?? obj.font;
        if (font) {
          item.style.fontFamily = font.family;
          item.style.fontSize = font.size + "pt";
          item.style.fontWeight = font.bold ? "bold" : "normal";
          item.style.fontStyle = font.italic ? "italic" : "normal";
          item.style.textDecoration = [font.underline && "underline", font.strikeout && "line-through"].filter(Boolean).join(" ") || "none";
        }
        const background = drawingStyles.has(obj.id) ? drawingStyles.get(obj.id).fill : obj.background;
        if (background) item.style.backgroundColor = background;
        const fx = value?.styles ?? {};
        if (fx.FontSize) item.style.fontSize = fx.FontSize + "pt";
        if (fx.FontName) item.style.fontFamily = fx.FontName;
        if (fx.Alignment) item.style.textAlign = fx.Alignment === "General" ? "start" : fx.Alignment.toLowerCase();
        if (fx.Underline != null || fx.Strikeout != null) item.style.textDecoration = [
          (fx.Underline == null ? font?.underline ?? obj.underline : fx.Underline === "true") && "underline",
          (fx.Strikeout == null ? font?.strikeout : fx.Strikeout === "true") && "line-through"].filter(Boolean).join(" ") || "none";
        const framed = ["Picture", "OLE object", "BLOB field"].includes(obj.kind);
        for (const side of ["Left","Right","Top","Bottom"]) if (fx[side+"Line"] && !framed) {
          item.style["border"+side+"Style"] = fx[side+"Line"].toLowerCase();
          item.style["border"+side+"Width"] = "1px";
        }
        if (fx.BorderColor) item.style.borderColor = fx.BorderColor;
        if (value?.color) item.style.color = value.color;
        if (value?.background && !framed) item.style.backgroundColor = value.background;
        if (value?.bold != null) item.style.fontWeight = value.bold ? "bold" : "normal";
        if (value?.italic != null) item.style.fontStyle = value.italic ? "italic" : "normal";
        if (obj.gridId) {
          const host = section.objects.find(o => o.id === obj.gridId);
          item.classList.toggle("grid-cell", !!(grids.get(obj.gridId) ?? host?.crossTab?.options)?.showGrid);
          entry.classList.add("cell-entry");
        }
        if (show && (!state.preview || !hidden) && !obj.stroke?.endsAtTop && obj.stroke?.endSection > sectionIndex && obj.stroke.endSection < layout.sections.length)
          spanning.push({item, obj, box:b, first:sectionIndex, rowFill:value?.background});
        else if (obj.stroke) paintShape(item, obj, obj.stroke.endsAtTop ? {...b, height:0} : b, value?.background);
        if (obj.pictureId != null && layout.pictures[obj.pictureId]?.dataUrl) {
          const picture = element("img");
          picture.alt = obj.name || "Embedded picture";
          picture.src = layout.pictures[obj.pictureId].dataUrl;
          item.replaceChildren(picture);
        }
        const runs = state.preview ? undefined : obj.textElements ?? (currentText(obj) === obj.text ? obj.captionLines : undefined);
        if (runs?.length) {
          item.replaceChildren();
          let paragraph = 0;
          for (const run of runs) {
            while (paragraph < run.paragraph) { item.append(document.createElement("br")); paragraph++; }
            const span = element("span", run.text);
            span.dataset.textElement = String(run.index);
            span.style.fontFamily = run.font.family;
            span.style.fontSize = run.font.size + "pt";
            span.style.fontWeight = run.font.bold ? "bold" : "normal";
            span.style.fontStyle = run.font.italic ? "italic" : "normal";
            span.style.textDecoration = [run.font.underline && "underline",run.font.strikeout && "line-through"].filter(Boolean).join(" ") || "none";
            if (run.color) span.style.color = run.color;
            if (obj.textElements) span.oncontextmenu = e => textElementMenu(e, obj, run, item);
            item.append(span);
          }
          item.style.textDecoration = "none";
        }
        if (framed) framePicture(item, obj.look?.frame, fx, value?.background);
        else if (["Text", "Field", "Field heading"].includes(obj.kind)) placeText(item, obj, fx.VerticalAlignment ?? obj.look?.verticalAlignment);
        item.title = fx.ToolTip ?? fx.Hyperlink ?? ((obj.name || obj.kind) + (currentText(obj) ? " · " + currentText(obj) : ""));
        canvasItems.set(obj, item);
        if (show) band.append(item);
      }
    }
    for (const reportGroup of reportGroups) {
      if (outlineItems.has(reportGroup)) continue;
      const entry = element("button", "Group by " + reportGroup.field);
      tree.append(entry);
      linkGroup(reportGroup, entry, picker);
    }
    const databaseFields = authoring?.databaseFields?.() ?? [];
    if (databaseFields.length) tree.append(outlineBuilders.databaseFieldOutline(databaseFields));
    if (layout.parameterDefinitions) tree.append(outlineBuilders.parameterOutline(layout.parameterDefinitions));
    if (layout.runningTotalOptions || layout.runningTotals?.length) tree.append(outlineBuilders.runningTotalOutline());
    if (layout.recordSorts || layout.recordSortFields?.length)
      tree.append(outlineBuilders.recordSortOutline(layout.recordSorts, layout.recordSortFields));
    // Draw a clipped portion in each section so the rule never paints over a section title.
    for (const {item, obj, box, first, rowFill} of spanning) {
      const last = obj.stroke.endSection, top = starts[first] + box.top / 15;
      const height = Math.max(1, starts[last] + obj.stroke.endBottom / 15 - top);
      const parts = [];
      for (let i = first; i <= last; i++) {
        const layer = element("div", undefined, "shape-fragment");
        const part = item.cloneNode(false);
        part.removeAttribute("aria-label");
        part.tabIndex = -1;
        part.style.top = (top - starts[i]) + "px";
        part.style.height = height + "px";
        paintShape(part, obj, {...box, height:height * 15}, rowFill);
        bindPropertyMenu(part, obj, first);
        part.onclick = () => select(obj);
        layer.setAttribute("aria-hidden", "true");
        layer.append(part);
        bands[i].prepend(layer);
        parts.push(part);
      }
      authoring?.fragments?.(item, parts);
      // The visible portions are clipped to the paper. Give the selectable surface
      // in the starting band the same limits, even for drawings wider than the page.
      item.style.width = `min(${item.style.width}, calc(100% - ${item.style.left}))`;
      item.style.height = Math.max(1, starts[first + 1] - top) + "px";
      item.replaceChildren();
      item.style.backgroundColor = "transparent";
      item.classList.add("drawn-shape");
    }
    sizeSheet();
  }

  return {renderReport, sizeSheet};
}
