import {showFormatEditor} from "./format-editor.js";
import {attachReportMenu, showPrintDateAndTime} from "./print-date-and-time.js";
import {showSubreportLinks} from "./subreport-links.js";
import {showParameterFields, showNewRunningTotal, showRunningTotalFields} from "./parameter-fields.js";
import {showGroupOrder, showGroupRank, groupRank, groupOrderText} from "./group-order.js";
import {createFormulaComponents} from "./formula-components.js";
import {drawingRefusal} from "./drawing-rules.js";
import {groupDatabaseFields} from "./database-fields.js";
import {showTextObjectEditor} from "./text-object.js";
import {createWebHistory} from "./studio-history.js";
import {createTextEditor} from "./studio-text-edit.js";
import {createFormulaWorkshop} from "./studio-workshop.js";
import {createOutlineBuilders} from "./studio-outline.js";
import {createReportRenderer} from "./studio-render.js";
import {createInspector} from "./studio-inspector.js";

const editorHost = globalThis.rptStudioHost;
const byId = id => document.getElementById(id);
const element = (tag, text, className) => {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
};

const state = {
  file: undefined,
  layout: undefined,
  selected: undefined,
  rowPreview: undefined,
  busy: false,
  preview: false,
  captionField: undefined,
  refreshParameterFields: undefined,
  refreshRunningTotalFields: undefined
};

const bindings = new Map(), labels = new Map(), boxes = new Map(), grids = new Map(), fonts = new Map(), groupOrders = new Map(), groupIntervals = new Map(), recordSortOrders = new Map(), suppressFormulas = new Map(), formatFormulas = new Map(), docs = new Map();
const drawingStyles = new Map();
const previewSummaries = new WeakMap();
const editMaps = {bindings, labels, bounds:boxes, grids, fonts, drawingStyles, groupOrders, groupIntervals, recordSortOrders, suppressFormulas, formatFormulas};
const editCount = () => Object.values(editMaps).reduce((total, map) => total + map.size, 0);
const design = () => Object.fromEntries(Object.entries(editMaps).map(([key, map]) => [key, Object.fromEntries(map)]));
const boundsOf = obj => boxes.get(obj.id) ?? obj.bounds;
function isDiagonal(obj) {
  if (obj.kind !== "Line") return false;
  const b = boundsOf(obj);
  if (b.width === obj.bounds.width && b.height === obj.bounds.height) return !!obj.isDiagonal;
  return !!obj.canDrawDiagonal && b.width > 0 && b.height > 0;
}
const canvasItems = new Map();
const outlineItems = new Map();
// Outline entries of the parameter fields by name; "" is the Parameter Fields heading.
const parameterItems = new Map();
const runningTotalItems = new Map();
const databaseFieldItems = new Map();
const sectionsByObject = new Map();
const formatTargets = new Map();
const objectList = [];
const currentText = obj => labels.get(obj.id) ?? (bindings.has(obj.id) ? "{" + bindings.get(obj.id) + "}" : obj.text);
const outlineText = obj => ((obj.kind === "Text" || obj.kind === "Field heading" || !obj.name) && currentText(obj).trim()) || obj.name || obj.kind;
const objectLabel = obj => outlineText(obj) === obj.name || !obj.name
  ? outlineText(obj) : outlineText(obj) + " (" + obj.name + ")";
const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
const isTextObject = obj => !!obj?.editable && (obj.kind === "Text" || obj.kind === "Field heading");
const singleLine = obj => boundsOf(obj).height / 15 <= (obj.fontSize || 10) * 2 && !currentText(obj).includes("\n");

function reportFonts(layout) {
  return [...new Set(["Arial", "Calibri", "Cambria", "Courier New", "Georgia", "Segoe UI", "Tahoma", "Times New Roman", "Verdana",
    ...layout.sections.flatMap(section => section.objects.map(obj => obj.fontName)).filter(Boolean)])];
}

function formatCaption(obj) {
  if (obj?.formatCommand) return obj.formatCommand === "Format Object" ? obj.formatCommand : obj.formatCommand + "…";
  if (state.layout?.groups?.includes(obj)) return "Format Group…";
  if (state.layout?.sections?.includes(obj)) return "Section Expert…";
  return "Format Object";
}

function notify(message = "", error = false) {
  byId("notice").textContent = message;
  byId("notice").classList.toggle("error", error);
}

const webHistory = createWebHistory({
  state, byId, editorHost, docs, design, editCount,
  setDocument: (...args) => setDocument(...args)
});

// A copy replaces the open browser document. Don't take a snapshot while Apply
// can still change the formulas in that document.
function updateSave() {
  byId("save").disabled = !state.file || state.busy || !!byId("properties").querySelector('[aria-busy="true"]');
}

// gesture names the Edit Text Object session that made the change. The host and the web
// history put all changes of one session into one undo step.
function updateActions(gesture) {
  byId("open").disabled = state.busy;
  byId("formula-workshop").disabled = state.busy || !(state.layout?.canCreateScript || state.layout?.scripts?.length);
  updateSave();
  byId("workspace").inert = state.busy;
  const changes = editCount() === 1 ? "1 change" : editCount() + " changes";
  if (editorHost && state.layout) editorHost.changed(design(), gesture);
  if (!editorHost && state.layout) webHistory.update(gesture);
  if (state.layout?.legacyArchive) byId("summary").textContent = "Legacy Crystal report · Read-only";
  else if (state.layout) byId("summary").textContent = state.layout.sections.length + " sections · "
    + objectList.length + " objects" + (editCount() ? " · " + changes : !editorHost && webHistory.hasChanges() ? " · Unsaved changes" : "");
}

async function post(path, input, changes, extra = {}, mutation) {
  const form = new FormData();
  form.append("report", input);
  if (changes) {
    const root = docs.get("");
    if (root?.writeVersion !== 1 || !root.revision)
      throw new Error("The report engine and editor use different save protocols. Reopen the report with matching versions.");
    form.append("design", JSON.stringify({revision:root.revision,changes,...mutation}));
  }
  for (const [key, value] of Object.entries(extra)) form.append(key, value);
  const response = await fetch(path, { method: "POST", headers: { "X-RptStudio": changes ? "edit-v1" : "1" }, body: form });
  if (!response.ok) {
    let message = response.status === 413 ? "Choose a report of 16 MiB or less." : "The report could not be processed.";
    try { const value = await response.json(); if (typeof value === "string") message = value; } catch { /* no JSON body */ }
    throw new Error(message);
  }
  return response;
}

async function operation(action, onError = error => notify(error.message, true)) {
  if (state.busy) return;
  state.busy = true;
  updateActions();
  notify();
  try { await action(); }
  catch (error) { onError(error); }
  finally {
    state.busy = false;
    if (!state.layout) byId("filename").textContent = "Open a report";
    updateActions();
  }
}

function editSubreport(obj) {
  if (obj.subreportId && docs.has(obj.subreportId)) showScope(obj.subreportId);
}

const textEditor = createTextEditor({
  state, byId, element, editorHost, labels, canvasItems, outlineItems, formatTargets, objectList,
  currentText, outlineText, objectLabel, isTextObject, singleLine,
  select: (...args) => inspector.select(...args),
  notify, updateActions,
  endWebGesture: gesture => webHistory.endGesture(gesture)
});

const openWorkshop = createFormulaWorkshop({
  state, byId, editorHost, docs, design, post, read,
  setDocument: (...args) => setDocument(...args),
  select: (...args) => inspector.select(...args),
  notify, outlineItems, canvasItems, objectList, createFormulaComponents
});

const authoring = editorHost?.createCanvas({
  formatCaption, navigateMenu, editFormula: openWorkshop, editSubreport, subreportLinks: openSubreportLinks,
  boundsOf, select: (...args) => inspector.select(...args), reportMenu, notify, isDiagonal, docs, showScope, objectLabel,
  canvasItem: obj => canvasItems.get(obj),
  move(obj, bounds) {
    if (Object.keys(bounds).every(k => bounds[k] === obj.bounds[k])) boxes.delete(obj.id);
    else boxes.set(obj.id, bounds);
    renderer.renderReport(); inspector.select(obj); updateActions();
  },
  async insert(control) {
    await operation(() => editorHost.insert(control));
    if (byId("scope").value === control.scope && state.selected?.name === control.name)
      canvasItems.get(state.selected)?.focus({preventScroll:true});
  },
  async insertGroup(group) {
    const before = state.layout;
    await operation(() => editorHost.insertGroup(group));
    if (state.layout !== before && state.selected && state.layout.groups.includes(state.selected) && byId("scope").value === group.scope) {
      const entry = outlineItems.get(state.selected);
      (entry?.offsetWidth ? entry : byId("object-picker")).focus({preventScroll:true});
    }
  },
  async insertCrossTab(crossTab) {
    await operation(() => editorHost.insertCrossTab(crossTab));
  },
  async deleteControl(obj) {
    if (!obj?.canDelete || !editorHost?.deleteControl) return;
    await operation(() => editorHost.deleteControl(obj.id, byId("scope").value));
  },
  properties(obj, opener, action) {
    inspector.select(obj);
    openFormat(obj, opener, action);
  },
  onFieldToolChange(source) {
    for (const [key, item] of databaseFieldItems) item.setAttribute("aria-pressed", String(source !== null && key === source));
  },
  editText: textEditor.editTextObject,
  formatText: openTextObject
});

const outlineBuilders = createOutlineBuilders({
  state, element, authoring, databaseFieldItems, parameterItems, runningTotalItems, recordSortOrders,
  groupDatabaseFields, openRunningTotal, openRunningTotalFields, openParameterFields, updateActions, setRecordSort
});

const renderer = createReportRenderer({
  state, byId, element, clamp, authoring,
  fonts, grids, drawingStyles,
  canvasItems, outlineItems, sectionsByObject, formatTargets, parameterItems, databaseFieldItems, objectList,
  boundsOf, isDiagonal, currentText, outlineText, objectLabel, singleLine,
  select: (...args) => inspector.select(...args),
  bindPropertyMenu, textElementMenu,
  endTextEdit: textEditor.endTextEdit,
  outlineBuilders
});

const inspector = createInspector({
  state, byId, element, editorHost,
  bindings, labels, boxes, grids, fonts, drawingStyles, groupOrders, groupIntervals, suppressFormulas, formatFormulas,
  previewSummaries, canvasItems, outlineItems, sectionsByObject, objectList,
  boundsOf, isDiagonal, currentText, formatCaption, drawingRefusal,
  design, post, read,
  setDocument: (...args) => setDocument(...args),
  operation,
  renderReport: renderer.renderReport,
  updateActions, updateSave, notify,
  setCaption: textEditor.setCaption,
  editSubreport, openFormat, openTextObject, reportFonts, openSubreportLinks, openGroupOrder, groupOrderText, groupRank
});

async function openFormat(obj, opener, action, textElement) {
  if (state.busy || !formatTargets.has(obj)) return;
  const scope = byId("scope").value, revision = docs.get("").revision;
  const target = {scope,...formatTargets.get(obj)};
  if (textElement != null) target.textElement = textElement.index;
  const expertTitle = action === "Chart Expert" || action === "Cross-Tab Expert" ? action : null;
  if (expertTitle === "Chart Expert") target.chartExpert = true;
  if (expertTitle === "Cross-Tab Expert") target.crossTabExpert = true;
  const fromOutline = opener === outlineItems.get(obj);
  const fromInspector = opener?.id === "open-object-format";
  const restoreFocus = () => {
    const node = fromInspector ? byId("open-object-format") : fromOutline ? outlineItems.get(state.selected) : canvasItems.get(state.selected);
    (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
  };
  const current = () => { if (docs.get("").revision !== revision) throw new Error("The report changed. Reopen the Format Editor."); };
  try {
    const inspect = expertTitle ? target :
      target.section != null && target.placement == null ? {...target,includeSections:true} : {...target,formatDialog:true};
    const model = editorHost ? await editorHost.inspectFormat(inspect)
      : await (await post("/api/inspect-format",state.file,design(),{target:JSON.stringify(inspect)})).json();
    current();
    if (state.selected !== obj || scope !== byId("scope").value || !formatTargets.has(obj)) return;
    showFormatEditor(model, async (draft, section) => {
      current();
      const format = {target:section == null ? target : {...target,section},properties:[draft]};
      if (editorHost) await editorHost.checkObjectFormat(format);
      else await post("/api/check-object-format",state.file,design(),{format:JSON.stringify(format)});
    }, async (properties, otherSections) => {
      current();
      const format = {target,properties};
      if (otherSections.length) format.otherSections = otherSections;
      if (editorHost) await editorHost.setObjectFormat(format);
      else {
        const response = await post("/api/save",state.file,design(),{},{setObjectFormat:format});
        const edited = new File([await response.blob()],state.file.name,{type:state.file.type});
        setDocument(edited,await read(edited),undefined,scope);
        const placement = target.section != null ? (target.placement == null ? state.layout.sections[target.section] : state.layout.sections[target.section].objects[target.placement]) :
          objectList.find(o => o.formatIndex === target.index);
        inspector.select(target.group ? state.layout.groups.find(g => g.id === target.group) : placement, false, target.textElement);
      }
    }, restoreFocus, state.preview, target.placement == null ? target.section : undefined, textElement ? "Text Format" : expertTitle, docs.get("").formulaVocabulary, state.layout.formulaReferences);
  } catch (error) { notify(error.message,true); }
}

// Edit Text Object as a dialog, for text with several styles or with embedded fields.
async function openTextObject(obj, opener) {
  if (state.busy || state.preview || !obj.canFormatText || !formatTargets.has(obj)) return;
  textEditor.endTextEdit("commit", false);
  const scope = byId("scope").value, revision = docs.get("").revision, target = {scope, index:obj.formatIndex};
  const fromOutline = opener === outlineItems.get(obj), fromInspector = opener?.id === "open-text-object";
  // Captions and other edits that wait for the next save do not change the revision.
  const waiting = JSON.stringify(design());
  const current = () => {
    if (docs.get("")?.revision !== revision || JSON.stringify(design()) !== waiting) throw new Error("The report changed. Reopen Edit Text Object.");
  };
  try {
    const model = editorHost ? await editorHost.inspectText(target)
      : await (await post("/api/inspect-text", state.file, design(), {target:JSON.stringify(target)})).json();
    current();
    if (state.selected !== obj || scope !== byId("scope").value || state.preview) return;
    showTextObjectEditor({
      model, families:reportFonts(state.layout),
      apply:async paragraphs => {
        current();
        const content = {...target, paragraphs};
        if (editorHost) await editorHost.setTextContent(content);
        else await saveStructuralEdit({setTextContent:content}, scope, obj.id, target, current);
      },
      restoreFocus:() => {
        const node = fromInspector ? byId("open-text-object") : fromOutline ? outlineItems.get(state.selected) : canvasItems.get(state.selected);
        (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
      }
    });
  } catch (error) { notify(error.message, true); }
}

function openSubreportLinks(obj, opener) {
  if (state.busy || !obj.subreportId) return;
  const scope = byId("scope").value, index = obj.formatIndex, revision = docs.get("").revision;
  const fromOutline = opener === outlineItems.get(obj);
  showSubreportLinks(state.layout, obj, state.preview, async changes => {
    if (revision !== docs.get("").revision) throw new Error("The report changed. Reopen Subreport Links.");
    if (editorHost) await editorHost.setSubreportLinks(changes,{scope,index});
    else {
      const response = await post("/api/save",state.file,design(),{},{setSubreportLinks:changes});
      const edited = new File([await response.blob()],state.file.name,{type:state.file.type});
      setDocument(edited, await read(edited), undefined, scope);
      inspector.select(objectList.find(o => o.formatIndex === index));
    }
  }, () => {
    const node = fromOutline ? outlineItems.get(state.selected) : canvasItems.get(state.selected);
    (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
  });
}

function bindPropertyMenu(node, obj, sectionIndex) {
  if (authoring) { authoring.context(node, obj, sectionIndex); return; }
  node.oncontextmenu = e => webPropertiesMenu(e, obj);
  node.addEventListener("keydown", e => {
    if (e.key === "ContextMenu" || (e.shiftKey && e.key === "F10")) webPropertiesMenu(e, obj);
  });
}

function textElementMenu(event, obj, run, opener) {
  showPropertyMenu(event, obj, opener, add => {
    const edit = () => openFormat(obj, opener, undefined, run);
    add("Text Formatting…", edit);
    if (run.isField) add("Format Embedded Field…", edit);
    if (obj.canFormatText) add("Edit Text Object…", () => openTextObject(obj, opener));
  }, run.index);
}

function reportMenu(menu, selectedOpener, close) {
  const commands = [
    {label:"Set Print Date and Time…", available:() => !state.preview && !!docs.get("")?.printDateAndTime,
      open:() => openPrintDateAndTime(selectedOpener(), close)},
    {label:"Parameter Fields…", available:() => !state.preview && !!state.layout?.parameterDefinitions,
      open:() => { const opener = selectedOpener(); close(); openParameterFields(opener); }},
    {label:"New Running Total…", available:() => !state.preview && !!state.layout?.runningTotalOptions,
      open:() => { const opener = selectedOpener(); close(); openRunningTotal(opener); }},
    {label:"Running Total Fields…", available:() => !state.preview && !!(state.layout?.runningTotalOptions || state.layout?.runningTotalEntries?.length),
      open:() => { const opener = selectedOpener(); close(); openRunningTotalFields(opener); }}
  ];
  return attachReportMenu(menu, commands);
}

function openPrintDateAndTime(opener, close) {
  close();
  const root = docs.get("");
  if (state.busy || state.preview || !root?.printDateAndTime) return;
  const scope = byId("scope").value, id = state.selected?.id;
  const target = formatTargets.get(state.selected);
  const fromOutline = opener === outlineItems.get(state.selected);
  showPrintDateAndTime(root.printDateAndTime, async setting => {
    const current = () => {
      if (docs.get("")?.revision !== root.revision) throw new Error("The report changed. Reopen Set Print Date and Time.");
    };
    current();
    if (editorHost) await editorHost.setPrintDateAndTime(setting, {scope,id,...target});
    else await saveStructuralEdit({setPrintDateAndTime:setting}, scope, id, target, current);
  }, () => {
    const node = opener?.isConnected ? opener : fromOutline ? outlineItems.get(state.selected) : canvasItems.get(state.selected);
    (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
  });
}

// A new paragraph can move a later object's records and give its old ID to
// another control. Follow the placement in its own report across the save.
function savedSelection(model, scope, id, target) {
  if (target?.index == null && target?.section == null) return id;
  let page = model;
  for (const step of scope.split("/").filter(Boolean))
    page = page?.subreports.find(child => child.id.split("/").at(-1) === step)?.layout;
  if (target.section != null) {
    const section = page?.sections[target.section];
    return target.placement == null ? section?.id : section?.objects[target.placement]?.id;
  }
  return page?.sections.flatMap(s => s.objects).find(obj => obj.formatIndex === target.index)?.id;
}

async function saveStructuralEdit(mutation, scope, id, target, current) {
  if (state.busy) throw new Error("Wait for the current change to finish.");
  await operation(async () => {
    const response = await post("/api/save", state.file, design(), {}, mutation);
    const edited = new File([await response.blob()], state.file.name, {type:state.file.type});
    const model = await read(edited);
    current();
    if (model.revision === docs.get("")?.revision && !editCount()) return;
    setDocument(edited, model, savedSelection(model, scope, id, target), scope);
  }, error => { throw error; });
}

function openRunningTotal(opener) {
  if (state.busy || state.preview || !state.layout?.runningTotalOptions) return;
  const scope = byId("scope").value, revision = docs.get("")?.revision;
  const current = () => {
    if (docs.get("")?.revision !== revision || byId("scope").value !== scope || !docs.has(scope))
      throw new Error("The report changed. Reopen Create Running Total.");
  };
  let created;
  showNewRunningTotal({
    options:state.layout.runningTotalOptions, groups:state.layout.groups,
    canPlace:!!authoring && state.layout.sections.some(s => s.canInsert),
    save:async definition => {
      current();
      const total = {scope, ...definition}, id = state.selected?.id, target = formatTargets.get(state.selected);
      if (editorHost) await editorHost.insertRunningTotal(total, {scope, id, ...target});
      else await saveStructuralEdit({insertRunningTotal:total}, scope, id, target, current);
      created = "#" + total.name;
    },
    restoreFocus:() => {
      if (created && authoring?.selectRunningTotal(created)) return;
      const button = opener?.isConnected ? opener : byId("tree").querySelector(".running-total-new");
      (button?.offsetWidth ? button : byId("object-picker"))?.focus({preventScroll:true});
    }
  });
}

function openRunningTotalFields(opener, selectName) {
  if (state.busy || state.preview || !(state.layout?.runningTotalOptions || state.layout?.runningTotalEntries?.length)) return;
  const scope = byId("scope").value;
  const page = () => docs.get(scope);
  state.refreshRunningTotalFields = showRunningTotalFields({
    title: "Running Total Fields",
    read: () => ({revision:docs.get("")?.revision, entries:page()?.runningTotalEntries ?? [], options:page()?.runningTotalOptions ?? null, groups:page()?.groups ?? []}),
    save: (change, revision) => setRunningTotal({scope, ...change}, revision),
    create: (definition, revision) => setRunningTotal({scope, action:"Create", definition:{scope, ...definition}}, revision),
    restoreFocus: chosen => {
      state.refreshRunningTotalFields = undefined;
      const node = opener?.isConnected ? opener : runningTotalItems.get(chosen) ?? runningTotalItems.get("");
      (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
    }
  }, selectName);
}

async function setRunningTotal(change, revision) {
  const current = () => {
    if (docs.get("")?.revision !== revision || byId("scope").value !== change.scope || !docs.has(change.scope))
      throw new Error("The report changed. Close the dialog and try again.");
  };
  current();
  const placed = docs.get(change.scope)?.runningTotalEntries?.find(r => r.name === change.name)?.placedCount ?? 0;
  const keep = change.action !== "Delete" || !placed;
  const id = keep ? state.selected?.id : undefined, target = keep ? formatTargets.get(state.selected) : undefined;
  const payload = change.action === "Edit" && change.definition ? {...change, definition:{scope:change.scope, ...change.definition}} : change;
  if (editorHost) await editorHost.setRunningTotal(payload, {scope:change.scope, id, ...target});
  else await saveStructuralEdit({setRunningTotal:payload}, change.scope, id, target, current);
}

async function setRecordSort(change) {
  if (state.busy || state.preview) return;
  const scope = byId("scope").value, revision = docs.get("")?.revision;
  const current = () => {
    if (docs.get("")?.revision !== revision || byId("scope").value !== scope || !docs.has(scope))
      throw new Error("The report changed. Select the sort again.");
  };
  try {
    current();
    const payload = {scope, ...change};
    if (editorHost) await operation(() => editorHost.setRecordSort(payload));
    else await saveStructuralEdit({setRecordSort:payload}, scope, undefined, undefined, current);
  } catch (error) { notify(error.message, true); }
}

// A pending direction is saved with the new order, which then replaces it.
// A Top N or Bottom N has its own dialog, which also creates the ranking of a plain group.
function openGroupOrder(group, ranking = !!groupRank(group)) {
  if (state.busy || state.preview || !(ranking ? groupRank(group) || group.rankField : group.canSetOrder)) return;
  const scope = byId("scope").value, revision = docs.get("")?.revision;
  const current = () => {
    if (docs.get("")?.revision !== revision || byId("scope").value !== scope || !docs.has(scope))
      throw new Error("The report changed. Close the dialog and try again.");
  };
  (ranking ? showGroupRank : showGroupOrder)({
    group, order:groupOrders.get(group.id) ?? group.order,
    save:async change => {
      current();
      const payload = {scope, group:group.id, ...change};
      if (editorHost) await editorHost.setGroupOrder(payload);
      else await saveStructuralEdit({setGroupOrder:payload}, scope, group.id, undefined, current);
    },
    // A new ranking replaces the button that created it with the one that changes it.
    restoreFocus:() => ((ranking ? byId("group-rank-create") : null) ?? byId("group-order-change") ?? byId("object-picker"))?.focus({preventScroll:true})
  });
}

// Field Explorer > Parameter Fields of the report or subreport on show.
function openParameterFields(opener, selectName, createNew = false) {
  if (state.busy || state.preview || !state.layout?.parameterDefinitions) return;
  const scope = byId("scope").value;
  const name = scope ? byId("scope").selectedOptions[0]?.textContent : "";
  const page = () => docs.get(scope);
  state.refreshParameterFields = showParameterFields({
    title: name ? "Parameter Fields · " + name : "Parameter Fields",
    read: () => ({revision:docs.get("")?.revision, definitions:page()?.parameterDefinitions ?? [], canCreate:!!page()?.canCreateParameter,
      reason:page()?.parameterReadOnlyReason}),
    save: (change, revision) => setParameter({scope, ...change}, revision),
    // Fetch and Import need the host's file and database pickers. The browser editor has none.
    fillList: editorHost?.parameterList ? (kind, request) => editorHost.parameterList(kind, request) : undefined,
    restoreFocus: chosen => {
      state.refreshParameterFields = undefined;
      const node = opener?.isConnected ? opener : parameterItems.get(chosen) ?? parameterItems.get("");
      (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
    }
  }, selectName, createNew);
}

async function setParameter(change, revision) {
  const current = () => {
    if (docs.get("")?.revision !== revision || !docs.has(change.scope)) throw new Error("The report changed. Reopen Parameter Fields.");
  };
  current();
  // Deleting a parameter deletes its placed fields. The controls after them get other format
  // indexes, so the selection goes instead of moving to another control.
  const placed = docs.get(change.scope)?.parameterDefinitions?.find(p => p.definition.name === change.name)?.placedCount;
  const keep = change.action !== "Delete" || !placed;
  const id = keep ? state.selected?.id : undefined, target = keep ? formatTargets.get(state.selected) : undefined;
  if (editorHost) await editorHost.setParameter(change, {scope:change.scope, id, ...target});
  else await saveStructuralEdit({setParameter:change}, change.scope, id, target, current);
}

function navigateMenu(event) {
  const items = [...event.currentTarget.querySelectorAll(':scope > [role="menuitem"]:not([hidden]):not(:disabled)')];
  const i = items.indexOf(document.activeElement);
  const next = {ArrowDown:(i+1)%items.length, ArrowUp:(i+items.length-1)%items.length, Home:0, End:items.length-1}[event.key];
  if (items.length && next != null) { event.preventDefault(); items[next].focus(); }
}

function webPropertiesMenu(event,obj) {
  const opener = event.currentTarget;
  showPropertyMenu(event, obj, opener, add => {
    if (!state.preview && obj.formulaOrdinal != null) add("Edit Formula…", () => openWorkshop(obj,opener));
    if (!state.preview && isTextObject(obj)) add("Edit Text Object", () => textEditor.editTextObject(obj,opener));
    if (!state.preview && obj.canFormatText) add(isTextObject(obj) ? "Edit Formatted Text…" : "Edit Text Object…", () => openTextObject(obj,opener));
    if (obj.subreportId) add("Edit Subreport", () => editSubreport(obj));
    add(formatCaption(obj), () => openFormat(obj,opener));
    if (obj.subreportId) add("Change Subreport Links…", () => openSubreportLinks(obj,opener));
    if (obj.hasChartExpert) add("Chart Expert…", () => openFormat(obj,opener,"Chart Expert"));
    if (obj.crossTab) add("Cross-Tab Expert…", () => openFormat(obj,opener,"Cross-Tab Expert"));
  });
}

function showPropertyMenu(event, obj, opener, populate, textElement) {
  event.preventDefault(); event.stopPropagation(); inspector.select(obj, false, textElement);
  const previous = document.querySelector(".web-properties-menu");
  if (previous) { previous.onfocusout = null; previous.remove(); }
  const menu = element("div", undefined, editorHost ? "web-properties-menu control-context-menu" : "web-properties-menu");
  menu.setAttribute("role","menu");
  // Chromium sends focusout synchronously when a focused menu is removed.
  const close = () => { menu.onfocusout = null; menu.remove(); };
  populate((label, action) => {
    const button = element("button",label);
    button.type = "button";
    button.setAttribute("role","menuitem");
    button.onclick = () => { close(); action(); };
    menu.append(button);
  });
  if (textElement == null) reportMenu(menu, () => opener, close)();
  menu.onfocusout = e => { if (!menu.contains(e.relatedTarget)) close(); };
  menu.onkeydown = e => {
    if (e.key === "Escape") { e.preventDefault(); close(); opener.focus(); }
    else navigateMenu(e);
  };
  document.body.append(menu);
  const b = opener.getBoundingClientRect();
  menu.style.left = Math.max(0,Math.min(event.clientX || b.left,innerWidth-menu.offsetWidth)) + "px";
  menu.style.top = Math.max(0,Math.min(event.clientY || b.bottom,innerHeight-menu.offsetHeight)) + "px";
  menu.firstElementChild.focus();
}

async function read(input) {
  if (input.size > 16 * 1024 * 1024) throw new Error("Choose a report of 16 MiB or less.");
  return (await post("/api/open", input)).json();
}

function setDocument(input, model, selectId, scope = "", changes = {}, selectName, pictureIndex, textElement) {
  delete byId("row-preview").dataset.row;
  state.file = input;
  docs.clear();
  for (const [key, map] of Object.entries(editMaps)) {
    map.clear();
    for (const [id, value] of Object.entries(changes[key] ?? {})) map.set(id, value);
  }
  const picker = byId("scope"); picker.replaceChildren();
  function add(id, name, page) {
    docs.set(id, page);
    const option = element("option", name); option.value = id; picker.append(option);
    for (const child of page.subreports) add(child.id, child.name, child.layout);
  }
  add("", "Main report", model);
  byId("scope-label").hidden = docs.size < 2;
  byId("filename").textContent = state.file.name;
  document.title = state.file.name + " · RptStudio";
  showScope(docs.has(scope) ? scope : "", selectId, selectName, pictureIndex, textElement);
  state.refreshParameterFields?.();
  state.refreshRunningTotalFields?.();
}

function showScope(id, selectId, selectName, pictureIndex, textElement) {
  state.rowPreview = undefined;
  byId("scope").value = id;
  state.layout = docs.get(id);
  for (const mode of ["design","preview","row-preview"]) byId(mode).disabled = !!state.layout.legacyArchive;
  renderer.renderReport();
  const groups = state.layout.groups ?? [];
  const target = pictureIndex != null ? objectList.find(obj => obj.databasePictureIndex === pictureIndex)
    : selectName ? objectList.find(obj => obj.name === selectName)
    : objectList.find(obj => obj.id === selectId) ?? groups.find(group => group.id === selectId) ?? state.layout.sections.find(section => section.id === selectId);
  inspector.select(target ?? objectList.find(obj => obj.editable) ?? objectList[0] ?? groups[0], false, textElement);
  if (!state.busy && selectName && state.selected?.name === selectName) canvasItems.get(state.selected)?.focus({preventScroll:true});
  updateActions();
}
byId("scope").onchange = e => showScope(e.target.value);

byId("open").onclick = () => byId("file").click();
byId("file").onchange = event => {
  const input = event.target.files[0];
  event.target.value = "";
  if (!input || (webHistory.hasChanges() && !confirm("Discard the unsaved changes and open another report?"))) return;
  operation(async () => webHistory.openDocument(input, await read(input)));
};

byId("save").onclick = () => operation(async () => {
  const blob = await (await post("/api/save", state.file, design())).blob();
  const base = state.file.name.replace(/\.rpt$/i, "").replace(/-edited$/i, "");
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
  webHistory.markSaved(verified.revision);
  const scope = byId("scope").value;
  const id = savedSelection(verified, scope, state.selected?.id, formatTargets.get(state.selected));
  setDocument(saved, verified, id, scope);
  notify("Downloaded " + saved.name + ". The edited copy is open.");
});

window.addEventListener("beforeunload", event => {
  if (!editorHost && webHistory.hasChanges()) { event.preventDefault(); event.returnValue = ""; }
});

function setMode(isPreview) {
  if (!isPreview) state.rowPreview = undefined;
  state.preview = isPreview;
  byId("design").setAttribute("aria-pressed", String(!state.preview));
  byId("preview").setAttribute("aria-pressed", String(state.preview));
  byId("canvas-title").textContent = state.preview ? "Template preview" : "Section layout";
  byId("workspace").classList.toggle("preview", state.preview);
  if (state.layout) {
    renderer.renderReport();
    inspector.select(state.selected);
  }
}
byId("design").onclick = () => setMode(false);
byId("preview").onclick = () => { state.rowPreview = undefined; setMode(true); notify(); };
byId("row-preview").onclick = () => {
  const dialog = element("dialog"), heading = element("h2","Preview a row"), input = element("textarea"), label = element("label","JSON row");
  input.rows = 7; input.cols = 50; input.value = byId("row-preview").dataset.row || "{}";
  label.append(input);
  const hint = element("p",'Use report field names, such as {"Orders.Amount": 20, "?ShowPrices": true}.');
  const apply = element("button","Calculate row"), cancel = element("button","Cancel"), error = element("p");
  cancel.onclick = () => dialog.close();
  apply.onclick = async () => {
    const scope = byId("scope").value, active = state.layout;
    apply.disabled = input.readOnly = true;
    error.textContent = "";
    try {
      const data = input.value;
      // A character limit on the textarea silently drops the end of a paste.
      if (data.length > 256 * 1024 || new Blob([data]).size > 256 * 1024)
        throw new Error("Use a preview row of 256 KiB or less.");
      const result = editorHost ? await editorHost.row(scope,data)
        : await (await post("/api/preview-row", state.file, design(), {id:scope,data:new Blob([data])})).json();
      // Cancel and Escape dismiss this request even if the same report is still open.
      if (!dialog.open) return;
      if (state.layout === active) {
        byId("row-preview").dataset.row = data;
        state.rowPreview = result; setMode(true);
        notify(result.diagnostics.join("\n"), result.diagnostics.length > 0);
      }
      dialog.close();
    } catch (e) {
      if (dialog.open) error.textContent = e.message;
    } finally {
      apply.disabled = input.readOnly = false;
    }
  };
  dialog.append(heading, hint, label, error, apply, cancel);
  dialog.onclose = () => dialog.remove();
  document.body.append(dialog); dialog.showModal(); input.focus();
};

// The compact object picker only lists placed objects. Keep the whole
// outline available when an editor group is too narrow for the sidebar.
if (authoring) {
  const toggle = element("button", "Report outline");
  toggle.type = "button";
  toggle.id = "outline-toggle";
  toggle.setAttribute("aria-controls", "tree");
  toggle.setAttribute("aria-expanded", "false");
  toggle.onclick = () => toggle.setAttribute("aria-expanded", String(toggle.getAttribute("aria-expanded") !== "true"));
  byId("tree").before(toggle);
}
byId("object-picker").onchange = e => {
  const value = e.target.value;
  inspector.select(value.startsWith("group:") ? state.layout.groups.find(group => group.id === value.slice(6))
    : value.startsWith("section:") ? state.layout.sections.find(sec => sec.id === value.slice(8))
    : objectList[Number(value)], true);
};

if (editorHost) {
  editorHost.start((name, model, edits, selection) => {
    setDocument({name}, model, selection?.id ?? state.selected?.id, selection?.scope ?? byId("scope").value, edits, selection?.name, selection?.pictureIndex, selection?.textElement);
    if (selection?.focusCanvas && !state.busy && byId("scope").value === selection.scope && state.selected?.id === selection.id)
      canvasItems.get(state.selected)?.focus({preventScroll:true});
  });
} else operation(async () => {
  const response = await fetch("/sample.rpt");
  if (!response.ok) throw new Error("The sample is unavailable. Use Open report to choose a file.");
  const sample = new File([await response.blob()], "ReportCustomer.rpt", { type: "application/octet-stream" });
  webHistory.openDocument(sample, await read(sample));
});
