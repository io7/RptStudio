const byId = id => document.getElementById(id);
const element = (tag, text, className) => {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
};

let file, layout, selected, busy = false, preview = false;
let edits = new Map();
const canvasItems = new Map();
const outlineItems = new Map();
const sectionsByObject = new Map();
const objectList = [];
const currentText = obj => edits.get(obj.name) ?? obj.text;
const outlineText = obj => (obj.kind === "Text" && currentText(obj).trim()) || obj.name || obj.kind;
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
  const changes = edits.size === 1 ? "1 change" : edits.size + " changes";
  if (layout) byId("summary").textContent = layout.sections.length + " sections · "
    + objectList.length + " objects" + (edits.size ? " · " + changes : "");
}

async function post(path, input, changes) {
  const form = new FormData();
  form.append("report", input);
  if (changes) form.append("edits", JSON.stringify(Object.fromEntries(changes)));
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

function setDocument(input, model, selectName) {
  file = input;
  layout = model;
  edits = new Map();
  byId("filename").textContent = file.name;
  document.title = file.name + " · RptStudio";
  renderReport();
  const initial = objectList.find(obj => obj.name === selectName)
    ?? objectList.find(obj => obj.editable) ?? objectList[0];
  select(initial);
  updateActions();
}

byId("open").onclick = () => byId("file").click();
byId("file").onchange = event => {
  const input = event.target.files[0];
  event.target.value = "";
  if (!input || (edits.size && !confirm("Discard the unsaved changes and open another report?"))) return;
  operation(async () => setDocument(input, await read(input)));
};

byId("save").onclick = () => operation(async () => {
  const blob = await (await post("/api/save", file, edits)).blob();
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
  setDocument(saved, verified, selected?.name);
  notify("Downloaded " + saved.name + ". The edited copy is open.");
});

window.addEventListener("beforeunload", event => {
  if (edits.size) { event.preventDefault(); event.returnValue = ""; }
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

  for (const section of layout.sections) {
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
    const height = Math.max(section.heightTwips, ...section.objects.map(obj => obj.bounds.top + obj.bounds.height));
    band.style.height = clamp(height / 15, preview ? 0 : 12, 6000) + "px";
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
      const item = element(preview ? "span" : "button", currentText(obj), "item " + obj.kind.toLowerCase());
      if (!preview) {
        item.type = "button";
        item.setAttribute("aria-label", "Select " + (obj.name || obj.kind));
        item.onclick = () => select(obj);
      }
      const b = obj.bounds;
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
      item.title = (obj.name || obj.kind) + (currentText(obj) ? " · " + currentText(obj) : "");
      canvasItems.set(obj, item);
      band.append(item);
    }
  }
  sizeSheet();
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
  if (obj.editable) {
    const label = element("label", "Label text"), input = element("input");
    label.htmlFor = input.id = "label-text";
    input.type = "text"; input.maxLength = 2048; input.value = currentText(obj);
    const reset = element("button", "Revert label", "revert");
    reset.type = "button";
    reset.disabled = !edits.has(obj.name);
    const change = () => {
      if (input.value === obj.text) edits.delete(obj.name); else edits.set(obj.name, input.value);
      const item = canvasItems.get(obj);
      item.textContent = input.value; item.title = obj.name + " · " + input.value;
      outlineItems.get(obj).textContent = outlineText(obj);
      outlineItems.get(obj).setAttribute("aria-label", objectLabel(obj));
      byId("object-picker").options[objectList.indexOf(obj)].textContent = objectLabel(obj);
      reset.disabled = !edits.has(obj.name);
      notify(); updateActions();
    };
    input.oninput = change;
    reset.onclick = () => { input.value = obj.text; change(); input.focus(); };
    properties.append(label, input, reset);
  } else {
    const text = obj.text ? obj.text + " · Read-only" : "Read-only object";
    properties.append(element("p", text));
  }
  const measures = element("details", undefined, "measurements");
  measures.open = window.innerWidth > 700;
  measures.append(element("summary", "Position and size"));
  const list = element("dl");
  for (const [key, label] of [["left", "Left"], ["top", "Top"], ["width", "Width"], ["height", "Height"]]) {
    list.append(element("dt", label), element("dd", (obj.bounds[key] / 1440).toFixed(2) + " in"));
  }
  measures.append(list); properties.append(measures);
}

operation(async () => {
  const response = await fetch("/sample.rpt");
  if (!response.ok) throw new Error("The sample is unavailable. Use Open report to choose a file.");
  const sample = new File([await response.blob()], "ReportCustomer.rpt", { type: "application/octet-stream" });
  setDocument(sample, await read(sample));
});
