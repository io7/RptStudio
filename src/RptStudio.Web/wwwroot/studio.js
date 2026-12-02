const editorHost = globalThis.rptStudioHost;
const byId = id => document.getElementById(id);
const element = (tag, text, className) => {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
};

let file, layout, selected, busy = false, preview = false;
const bindings = new Map(), labels = new Map(), boxes = new Map(), grids = new Map(), docs = new Map();
const editCount = () => bindings.size + labels.size + boxes.size + grids.size;
const design = () => ({bindings: Object.fromEntries(bindings), labels: Object.fromEntries(labels), bounds: Object.fromEntries(boxes), grids: Object.fromEntries(grids)});
const boundsOf = obj => boxes.get(obj.id) ?? obj.bounds;
const canvasItems = new Map();
const outlineItems = new Map();
const sectionsByObject = new Map();
const objectList = [];
const currentText = obj => labels.get(obj.id) ?? (bindings.has(obj.id) ? "{" + bindings.get(obj.id) + "}" : obj.text);
const outlineText = obj => ((obj.kind === "Text" || obj.kind === "Field heading" || !obj.name) && currentText(obj).trim()) || obj.name || obj.kind;
const objectLabel = obj => outlineText(obj) === obj.name || !obj.name
  ? outlineText(obj) : outlineText(obj) + " (" + obj.name + ")";
const clamp = (value, min, max) => Math.min(max, Math.max(min, value));

function notify(message = "", error = false) {
  byId("notice").textContent = message;
  byId("notice").classList.toggle("error", error);
}

function updateActions() {
  byId("open").disabled = busy;
  byId("save").disabled = !file || busy;
  byId("workspace").inert = busy;
  const changes = editCount() === 1 ? "1 change" : editCount() + " changes";
  if (editorHost && layout) editorHost.changed(design());
  if (layout) byId("summary").textContent = layout.sections.length + " sections · "
    + objectList.length + " objects" + (editCount() ? " · " + changes : "");
}

async function post(path, input, changes, extra = {}) {
  const form = new FormData();
  form.append("report", input);
  if (changes) form.append("design", JSON.stringify(changes));
  for (const [key, value] of Object.entries(extra)) form.append(key, value);
  const response = await fetch(path, { method: "POST", headers: { "X-RptStudio": "1" }, body: form });
  if (!response.ok) {
    let message = response.status === 413 ? "Choose a report of 16 MiB or less." : "The report could not be processed.";
    try { const value = await response.json(); if (typeof value === "string") message = value; } catch { /* no JSON body */ }
    throw new Error(message);
  }
  return response;
}

async function operation(action) {
  if (busy) return;
  busy = true;
  updateActions();
  notify();
  try { await action(); }
  catch (error) { notify(error.message, true); }
  finally {
    busy = false;
    if (!layout) byId("filename").textContent = "Open a report";
    updateActions();
  }
}

async function read(input) {
  if (input.size > 16 * 1024 * 1024) throw new Error("Choose a report of 16 MiB or less.");
  return (await post("/api/open", input)).json();
}

function setDocument(input, model, selectId, scope = "", changes = {}) {
  file = input;
  bindings.clear(); labels.clear(); boxes.clear(); grids.clear(); docs.clear();
  for (const [key, map] of Object.entries({labels, bounds:boxes, grids, bindings}))
    for (const [id, value] of Object.entries(changes[key] ?? {})) map.set(id, value);
  const picker = byId("scope"); picker.replaceChildren();
  function add(id, name, page) {
    docs.set(id, page);
    const option = element("option", name); option.value = id; picker.append(option);
    for (const child of page.subreports) add(child.id, child.name, child.layout);
  }
  add("", "Main report", model);
  byId("scope-label").hidden = docs.size < 2;
  byId("filename").textContent = file.name;
  document.title = file.name + " · RptStudio";
  showScope(docs.has(scope) ? scope : "", selectId);
}
function showScope(id, selectId) {
  byId("scope").value = id;
  layout = docs.get(id);
  renderReport();
  select(objectList.find(obj => obj.id === selectId) ?? objectList.find(obj => obj.editable) ?? objectList[0]);
  updateActions();
}
byId("scope").onchange = e => showScope(e.target.value);

byId("open").onclick = () => byId("file").click();
byId("file").onchange = event => {
  const input = event.target.files[0];
  event.target.value = "";
  if (!input || (editCount() && !confirm("Discard the unsaved changes and open another report?"))) return;
  operation(async () => setDocument(input, await read(input)));
};

byId("save").onclick = () => operation(async () => {
  const blob = await (await post("/api/save", file, design())).blob();
  const base = file.name.replace(/\.rpt$/i, "").replace(/-edited$/i, "");
  const saved = new File([blob], base + "-edited.rpt", { type: "application/octet-stream" });
  const verified = await read(saved);
  const url = URL.createObjectURL(saved);
  const download = element("a");
  download.href = url;
  download.download = saved.name;
  document.body.append(download);
  download.click();
  download.remove();
  setTimeout(() => URL.revokeObjectURL(url), 60000);
  setDocument(saved, verified, selected?.id, byId("scope").value);
  notify("Downloaded " + saved.name + ". The edited copy is open.");
});

window.addEventListener("beforeunload", event => {
  if (!editorHost && editCount()) { event.preventDefault(); event.returnValue = ""; }
});

function setMode(isPreview) {
  preview = isPreview;
  byId("design").setAttribute("aria-pressed", String(!preview));
  byId("preview").setAttribute("aria-pressed", String(preview));
  byId("canvas-title").textContent = preview ? "Template preview" : "Section layout";
  byId("workspace").classList.toggle("preview", preview);
  if (layout) {
    renderReport();
    select(selected);
  }
}
byId("design").onclick = () => setMode(false);
byId("preview").onclick = () => setMode(true);
byId("zoom").onchange = sizeSheet;
byId("object-picker").onchange = e => select(objectList[Number(e.target.value)], true);

function sizeSheet() {
  if (!layout) return;
  const scroll = byId("scroll"), sheet = byId("sheet"), sizer = byId("sizer");
  const style = getComputedStyle(scroll);
  const available = scroll.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
  const zoom = byId("zoom").value;
  const scale = zoom === "fit" ? Math.min(1, available / sheet.offsetWidth) : Number(zoom);
  sheet.style.transform = "scale(" + scale + ")";
  sizer.style.width = Math.ceil(sheet.offsetWidth * scale) + "px";
  sizer.style.height = Math.ceil(sheet.offsetHeight * scale) + "px";
}
new ResizeObserver(sizeSheet).observe(byId("scroll"));

function renderReport() {
  const tree = byId("tree"), sheet = byId("sheet"), picker = byId("object-picker");
  tree.replaceChildren(); sheet.replaceChildren(); picker.replaceChildren();
  canvasItems.clear(); outlineItems.clear(); sectionsByObject.clear();
  objectList.length = 0;
  const width = clamp(layout.widthTwips / 15, 240, 4800);
  sheet.style.width = (width + 48) + "px";
  const ruler = element("div", undefined, "ruler");
  ruler.setAttribute("aria-hidden", "true");
  for (let inch = 0; inch * 96 < width; inch++) ruler.append(element("span", inch === 0 ? "0 in" : String(inch)));
  sheet.append(ruler);

  const bands = [], starts = [0], spanning = [];
  for (const [sectionIndex, section] of layout.sections.entries()) {
    const group = element("details"), heading = element("summary", section.name);
    heading.append(element("span", String(section.objects.length)));
    group.append(heading);
    group.open = section.objects.length > 0;
    tree.append(group);
    const options = element("optgroup");
    options.label = section.name;
    picker.append(options);
    const band = element("div", undefined, "band");
    if (!preview || !section.suppressed) {
      sheet.append(element("h3", section.name + (section.suppressed ? " (suppressed)" : ""), "bandname"), band);
    }
    const height = Math.max(section.heightTwips, ...section.objects.map(obj => {
      const bounds = boundsOf(obj);
      return bounds.top + (obj.stroke?.endSection > sectionIndex ? 0 : bounds.height);
    }));
    const bandHeight = preview && section.suppressed ? 0 : clamp(height / 15, preview ? 0 : 12, 6000);
    band.style.height = bandHeight + "px";
    bands.push(band);
    starts.push(starts[sectionIndex] + bandHeight);
    for (const obj of section.objects) {
      const index = objectList.push(obj) - 1;
      sectionsByObject.set(obj, section.name);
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
      const item = element(preview ? "span" : "button", currentText(obj), "item " + obj.kind.toLowerCase().replaceAll(" ", "-"));
      if (!preview) {
        item.type = "button";
        item.setAttribute("aria-label", "Select " + (obj.name || obj.kind));
        item.onclick = () => select(obj);
      }
      const b = boundsOf(obj);
      if (b.height / 15 <= (obj.fontSize || 10) * 2 && !currentText(obj).includes("\n"))
        item.classList.add("single-line");
      Object.assign(item.style, {
        left: b.left / 15 + "px", top: b.top / 15 + "px",
        width: Math.max(1, b.width / 15) + "px", height: Math.max(1, b.height / 15) + "px",
        fontFamily: obj.fontName || "Arial, sans-serif", fontSize: clamp(obj.fontSize || 10, 1, 400) + "pt",
        fontWeight: obj.bold ? "bold" : "normal", fontStyle: obj.italic ? "italic" : "normal",
        textDecoration: obj.underline ? "underline" : "none", textAlign: obj.alignment.toLowerCase()
      });
      if (obj.color) item.style.color = obj.color;
      if (obj.background) item.style.backgroundColor = obj.background;
      if (obj.gridId) {
        const host = section.objects.find(o => o.id === obj.gridId);
        item.classList.toggle("grid-cell", !!(grids.get(obj.gridId) ?? host?.crossTab?.options)?.showGrid);
        entry.classList.add("cell-entry");
      }
      if (obj.stroke?.endSection > sectionIndex && obj.stroke.endSection < layout.sections.length)
        spanning.push({item, obj, box:b, first:sectionIndex});
      else if (obj.stroke) paintShape(item, obj, b);
      item.title = (obj.name || obj.kind) + (currentText(obj) ? " · " + currentText(obj) : "");
      canvasItems.set(obj, item);
      band.append(item);
    }
  }
  // Draw a clipped portion in each section so the rule never paints over a section title.
  for (const {item, obj, box, first} of spanning) {
    const last = obj.stroke.endSection, top = starts[first] + box.top / 15;
    const height = Math.max(1, starts[last] + obj.stroke.endBottom / 15 - top);
    for (let i = first; i <= last; i++) {
      const layer = element("div", undefined, "shape-fragment");
      const part = item.cloneNode(false);
      part.removeAttribute("aria-label");
      part.tabIndex = -1;
      part.style.top = (top - starts[i]) + "px";
      part.style.height = height + "px";
      paintShape(part, obj, {...box, height:height * 15});
      layer.setAttribute("aria-hidden", "true");
      layer.append(part);
      bands[i].prepend(layer);
    }
    item.replaceChildren();
    item.style.backgroundColor = "transparent";
    item.classList.add("drawn-shape");
  }
  sizeSheet();
}

function paintShape(item, obj, b) {
  const stroke = obj.stroke, ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg"), shape = document.createElementNS(ns, obj.kind === "Box" ? "rect" : "line");
  svg.setAttribute("width","100%"); svg.setAttribute("height","100%");
  if (obj.kind === "Box") {
    shape.setAttribute("width","100%"); shape.setAttribute("height","100%"); shape.setAttribute("fill", obj.background || "none");
  } else {
    shape.setAttribute("x1","0"); shape.setAttribute("x2", b.width ? "100%" : "0");
    shape.setAttribute("y1", stroke.rising ? "100%" : "0"); shape.setAttribute("y2", !stroke.rising && b.height ? "100%" : "0");
  }
  shape.setAttribute("stroke", stroke.color || "black"); shape.setAttribute("stroke-width", Math.max(0.65, stroke.twips/15));
  svg.append(shape); item.replaceChildren(svg); item.classList.add("drawn-shape");
}

function addGridInspector(obj, properties) {
  const values = grids.get(obj.id) ?? obj.crossTab.options;
  const panel = element("div", undefined, "grid-settings");
  for (const [key, title] of [["showGrid","Grid lines"], ["rowGrandTotals","Row totals"], ["columnGrandTotals","Column totals"]]) {
    const check = element("input"); check.type="checkbox"; check.checked=values[key]; check.disabled = !obj.crossTab.canEditOptions;
    const label = element("label"); label.append(check, document.createTextNode(title)); panel.append(label);
    check.onchange = () => {
      const next = {...values, [key]:check.checked};
      if (Object.keys(next).every(k => next[k] === obj.crossTab.options[k])) grids.delete(obj.id); else grids.set(obj.id, next);
      renderReport(); select(obj); updateActions();
    };
  }
  const choose = element("input"); choose.type = "file"; choose.accept = ".json"; choose.hidden = true;
  const button = element("button","Preview with JSON data…");
  button.onclick = () => editorHost ? operation(async () => showGrid(await editorHost.preview(obj.id))) : choose.click();
  choose.onchange = () => operation(async () => {
    const input = choose.files[0]; if (!input) return;
    if (input.size > 256 * 1024) throw new Error("Choose a JSON file of 256 KiB or less.");
    const data = await (await post("/api/preview-grid", file, design(), {id:obj.id,data:await input.text()})).json();
    showGrid(data);
  });
  function showGrid(data) {
    if (!data) return;
    const dialog = element("dialog"), table = element("table"), header = element("tr");
    data.headers.forEach(h => header.append(element("th",h))); table.append(header);
    data.rows.forEach(r => { const tr=element("tr"); r.forEach(v=>tr.append(element("td",v))); table.append(tr); });
    const close = element("button","Close"); close.onclick = () => dialog.close();
    dialog.append(element("h2","Cross-tab preview"),table,close); document.body.append(dialog);
    dialog.onclose = () => dialog.remove(); dialog.showModal();
  }
  properties.append(panel, choose, button);
}

function select(obj, scrollTo = false) {
  selected = obj;
  for (const [key, button] of outlineItems) button.setAttribute("aria-current", String(key === obj));
  for (const [key, node] of canvasItems) node.classList.toggle("selected", !preview && key === obj);
  byId("object-picker").value = String(objectList.indexOf(obj));
  if (scrollTo && obj) canvasItems.get(obj)?.scrollIntoView({ block: "nearest", inline: "nearest" });
  const properties = byId("properties");
  properties.replaceChildren();
  if (!obj) { properties.append(element("p", "This report has no visible objects.")); return; }
  properties.append(element("h3", obj.name || obj.kind), element("p", sectionsByObject.get(obj) + " · " + obj.kind));
  if (obj.binding) properties.append(element("p", obj.binding));
  if (obj.bindingType) {
    const choices = element("select"); choices.setAttribute("aria-label", "Database field");
    for (const field of layout.bindings.filter(b => b.type === obj.bindingType)) {
      const option = element("option", field.source); option.value = field.source; choices.append(option);
    }
    choices.value = bindings.get(obj.id) ?? obj.binding;
    choices.onchange = () => {
      if (choices.value === obj.binding) bindings.delete(obj.id); else bindings.set(obj.id, choices.value);
      renderReport(); select(obj); updateActions();
    };
    properties.append(choices);
  }
  if (obj.detail) properties.append(element("p", obj.detail, "binding-detail"));
  if (obj.subreportId) {
    const open = element("button", "Open subreport"); open.onclick = () => showScope(obj.subreportId); properties.append(open);
  }
  if (obj.crossTab) addGridInspector(obj, properties);
  if (obj.editable) {
    const label = element("label", "Label text"), input = element("input");
    label.htmlFor = input.id = "label-text";
    input.type = "text"; input.maxLength = 2048; input.value = currentText(obj);
    const reset = element("button", "Revert label", "revert");
    reset.type = "button";
    reset.disabled = !labels.has(obj.id);
    const change = () => {
      if (input.value === obj.text) labels.delete(obj.id); else labels.set(obj.id, input.value);
      const item = canvasItems.get(obj);
      item.textContent = input.value; item.title = obj.name + " · " + input.value;
      outlineItems.get(obj).textContent = outlineText(obj);
      outlineItems.get(obj).setAttribute("aria-label", objectLabel(obj));
      byId("object-picker").options[objectList.indexOf(obj)].textContent = objectLabel(obj);
      reset.disabled = !labels.has(obj.id);
      notify(); updateActions();
    };
    input.oninput = change;
    reset.onclick = () => { input.value = obj.text; change(); input.focus(); };
    properties.append(label, input, reset);
  }
  const measures = element("details", undefined, "measurements");
  measures.open = window.innerWidth > 700;
  measures.append(element("summary", "Position and size"));
  const list = element("dl"), inputs = {};
  const bounds = boundsOf(obj);
  for (const [key, label] of [["left", "Left"], ["top", "Top"], ["width", "Width"], ["height", "Height"]]) {
    list.append(element("dt", label));
    const dd = element("dd");
    if (obj.canSetBounds) {
      const input = element("input"); input.type = "number"; input.min = "0"; input.max = "65535";
      input.readOnly = obj.verticalBoundsReadOnly && (key === "top" || key === "height");
      input.value = bounds[key]; input.setAttribute("aria-label", label + " in twips"); inputs[key] = input; dd.append(input);
    } else dd.textContent = bounds[key] + " twips";
    list.append(dd);
  }
  if (obj.canSetBounds) {
    const apply = element("button", "Apply bounds (twips)");
    apply.onclick = () => {
      const values = {};
      for (const [k, input] of Object.entries(inputs)) {
        if (!input.value || !input.checkValidity() || !Number.isInteger(input.valueAsNumber)) { input.reportValidity(); return; }
        values[k] = input.valueAsNumber;
      }
      if (Object.keys(values).every(k => obj.bounds[k] === values[k])) boxes.delete(obj.id); else boxes.set(obj.id, values);
      renderReport(); select(obj); updateActions();
    };
    measures.append(apply);
  }
  measures.append(list); properties.append(measures);
}

if (editorHost) {
  editorHost.start((name, model, edits) => setDocument({name}, model, selected?.id, byId("scope").value, edits));
} else operation(async () => {
  const response = await fetch("/sample.rpt");
  if (!response.ok) throw new Error("The sample is unavailable. Use Open report to choose a file.");
  const sample = new File([await response.blob()], "ReportCustomer.rpt", { type: "application/octet-stream" });
  setDocument(sample, await read(sample));
});
