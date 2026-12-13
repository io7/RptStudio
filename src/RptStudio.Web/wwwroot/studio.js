import {showFormatEditor} from "./format-editor.js";
import {attachReportMenu, showPrintDateAndTime} from "./print-date-and-time.js";
import {showSubreportLinks} from "./subreport-links.js";
import {showParameterFields, showNewRunningTotal} from "./parameter-fields.js";
import {createFormulaComponents} from "./formula-components.js";
import {drawingRefusal} from "./drawing-rules.js";
import {groupDatabaseFields} from "./database-fields.js";
const editorHost = globalThis.rptStudioHost;
const byId = id => document.getElementById(id);
const element = (tag, text, className) => {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
};

let file, layout, selected, rowPreview, busy = false, preview = false, textEdit, captionField;
const bindings = new Map(), labels = new Map(), boxes = new Map(), grids = new Map(), fonts = new Map(), groupOrders = new Map(), groupIntervals = new Map(), suppressFormulas = new Map(), formatFormulas = new Map(), docs = new Map();
const drawingStyles = new Map();
const previewSummaries = new WeakMap();
const editMaps = {bindings, labels, bounds:boxes, grids, fonts, drawingStyles, groupOrders, groupIntervals, suppressFormulas, formatFormulas};
const editCount = () => Object.values(editMaps).reduce((total, map) => total + map.size, 0);
const undoSteps = [], redoSteps = [];
let webState, savedWebRevision;
const hasWebChanges = () => file && (docs.get("")?.revision !== savedWebRevision || editCount() > 0);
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
const databaseFieldItems = new Map();
let refreshParameterFields;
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

function formatCaption(obj) {
  if (obj?.formatCommand) return obj.formatCommand === "Format Object" ? obj.formatCommand : obj.formatCommand + "…";
  if (layout?.groups?.includes(obj)) return "Format Group…";
  if (layout?.sections?.includes(obj)) return "Section Expert…";
  return "Format Object";
}

const authoring = editorHost?.createCanvas({
  formatCaption, navigateMenu, editFormula:openWorkshop, editSubreport, subreportLinks:openSubreportLinks,
  boundsOf, select, reportMenu, notify, isDiagonal, docs, showScope, objectLabel,
  canvasItem: obj => canvasItems.get(obj),
  move(obj, bounds) {
    if (Object.keys(bounds).every(k => bounds[k] === obj.bounds[k])) boxes.delete(obj.id);
    else boxes.set(obj.id, bounds);
    renderReport(); select(obj); updateActions();
  },
  async insert(control) {
    await operation(() => editorHost.insert(control));
    if (byId("scope").value === control.scope && selected?.name === control.name)
      canvasItems.get(selected)?.focus({preventScroll:true});
  },
  async insertGroup(group) {
    const before = layout;
    await operation(() => editorHost.insertGroup(group));
    if (layout !== before && selected && layout.groups.includes(selected) && byId("scope").value === group.scope) {
      const entry = outlineItems.get(selected);
      (entry?.offsetWidth ? entry : byId("object-picker")).focus({preventScroll:true});
    }
  },
  async deleteControl(obj) {
    if (!obj?.canDelete || !editorHost?.deleteControl) return;
    await operation(() => editorHost.deleteControl(obj.id, byId("scope").value));
  },
  properties(obj, opener, action) {
    select(obj);
    openFormat(obj, opener, action);
  },
  onFieldToolChange(source) {
    for (const [key, item] of databaseFieldItems) item.setAttribute("aria-pressed", String(source !== null && key === source));
  },
  editText: editTextObject
});

function notify(message = "", error = false) {
  byId("notice").textContent = message;
  byId("notice").classList.toggle("error", error);
}

// gesture names the Edit Text Object session that made the change. The host and the web
// history put all changes of one session into one undo step.
function updateActions(gesture) {
  byId("open").disabled = busy;
  byId("formula-workshop").disabled = busy || !(layout?.canCreateScript || layout?.scripts?.length);
  byId("save").disabled = !file || busy;
  byId("workspace").inert = busy;
  const changes = editCount() === 1 ? "1 change" : editCount() + " changes";
  if (editorHost && layout) editorHost.changed(design(), gesture);
  if (!editorHost && layout) updateWebHistory(gesture);
  if (layout?.legacyArchive) byId("summary").textContent = "Legacy Crystal report · Read-only";
  else if (layout) byId("summary").textContent = layout.sections.length + " sections · "
    + objectList.length + " objects" + (editCount() ? " · " + changes : !editorHost && hasWebChanges() ? " · Unsaved changes" : "");
}

// A picture rebind can add a native field declaration and shift the IDs of pending
// edits. Keep each edit map with the file and layout it addresses.
function updateWebHistory(gesture) {
  const changes = JSON.stringify(design());
  const changed = webState && (webState.file !== file || webState.changes !== changes);
  if (changed) {
    if (webState.gesture && webState.gesture !== gesture) endWebGesture(webState.gesture);
    // Only the first change of an Edit Text Object session keeps the state before it.
    if (!gesture || webState.gesture !== gesture) undoSteps.push(webState);
    if (!gesture) {
      if (undoSteps.length > 12) undoSteps.shift();
      redoSteps.length = 0;
    }
  }
  webState = {file, model:docs.get(""), changes, id:selected?.id, scope:byId("scope").value, gesture:changed ? gesture : webState?.gesture};
  byId("undo").disabled = busy || !undoSteps.length;
  byId("redo").disabled = busy || !!webState.gesture || !redoSteps.length;
}

// An Edit Text Object session that ended at its starting caption leaves no undo step.
function endWebGesture(gesture) {
  if (!webState || webState.gesture !== gesture) return;
  webState.gesture = undefined;
  const step = undoSteps.at(-1);
  if (step?.file === webState.file && step.changes === webState.changes) undoSteps.pop();
  else {
    redoSteps.length = 0;
    if (undoSteps.length > 12) undoSteps.shift();
  }
  byId("undo").disabled = busy || !undoSteps.length;
  byId("redo").disabled = busy || !redoSteps.length;
}

function stepWebHistory(from, to) {
  if (busy || !from.length) return;
  to.push(webState);
  const state = from.pop();
  webState = undefined;
  setDocument(state.file, state.model, state.id, state.scope, JSON.parse(state.changes));
}
byId("undo").onclick = () => stepWebHistory(undoSteps, redoSteps);
byId("redo").onclick = () => stepWebHistory(redoSteps, undoSteps);
if (!editorHost) document.addEventListener("keydown", event => {
  if (document.querySelector("dialog[open]")) return;
  if (!(event.ctrlKey || event.metaKey) || event.altKey || event.target.closest("input, textarea, [contenteditable=true]")) return;
  const key = event.key.toLowerCase();
  if (key !== "z" && key !== "y") return;
  event.preventDefault();
  if (key === "y" || event.shiftKey) stepWebHistory(redoSteps, undoSteps);
  else stepWebHistory(undoSteps, redoSteps);
});

function openWebDocument(input, model) {
  undoSteps.length = redoSteps.length = 0;
  webState = undefined;
  savedWebRevision = model.revision;
  setDocument(input, model);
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
  if (busy) return;
  busy = true;
  updateActions();
  notify();
  try { await action(); }
  catch (error) { onError(error); }
  finally {
    busy = false;
    if (!layout) byId("filename").textContent = "Open a report";
    updateActions();
  }
}

function editSubreport(obj) {
  if (obj.subreportId && docs.has(obj.subreportId)) showScope(obj.subreportId);
}

async function openFormat(obj, opener, action, textElement) {
  if (busy || !formatTargets.has(obj)) return;
  const scope = byId("scope").value, revision = docs.get("").revision;
  const target = {scope,...formatTargets.get(obj)};
  if (textElement != null) target.textElement = textElement.index;
  const expertTitle = action === "Chart Expert" || action === "Cross-Tab Expert" ? action : null;
  if (expertTitle === "Chart Expert") target.chartExpert = true;
  if (expertTitle === "Cross-Tab Expert") target.crossTabExpert = true;
  const fromOutline = opener === outlineItems.get(obj);
  const fromInspector = opener?.id === "open-object-format";
  const restoreFocus = () => {
    const node = fromInspector ? byId("open-object-format") : fromOutline ? outlineItems.get(selected) : canvasItems.get(selected);
    (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
  };
  const current = () => { if (docs.get("").revision !== revision) throw new Error("The report changed. Reopen the Format Editor."); };
  try {
    const inspect = expertTitle ? target :
      target.section != null && target.placement == null ? {...target,includeSections:true} : {...target,formatDialog:true};
    const model = editorHost ? await editorHost.inspectFormat(inspect)
      : await (await post("/api/inspect-format",file,design(),{target:JSON.stringify(inspect)})).json();
    current();
    if (selected !== obj || scope !== byId("scope").value || !formatTargets.has(obj)) return;
    showFormatEditor(model, async (draft, section) => {
      current();
      const format = {target:section == null ? target : {...target,section},properties:[draft]};
      if (editorHost) await editorHost.checkObjectFormat(format);
      else await post("/api/check-object-format",file,design(),{format:JSON.stringify(format)});
    }, async (properties, otherSections) => {
      current();
      const format = {target,properties};
      if (otherSections.length) format.otherSections = otherSections;
      if (editorHost) await editorHost.setObjectFormat(format);
      else {
        const response = await post("/api/save",file,design(),{},{setObjectFormat:format});
        const edited = new File([await response.blob()],file.name,{type:file.type});
        setDocument(edited,await read(edited),undefined,scope);
        const placement = target.section != null ? (target.placement == null ? layout.sections[target.section] : layout.sections[target.section].objects[target.placement]) :
          objectList.find(o => o.formatIndex === target.index);
        select(target.group ? layout.groups.find(g => g.id === target.group) : placement, false, target.textElement);
      }
    }, restoreFocus, preview, target.placement == null ? target.section : undefined, textElement ? "Text Format" : expertTitle, docs.get("").formulaVocabulary, layout.formulaReferences);
  } catch (error) { notify(error.message,true); }
}

// The sidebar label field and Edit Text Object both change a caption here. The edit goes
// into the labels map, so the host's existing edit, undo and save path writes it.
function setCaption(obj, value, gesture) {
  storeCaption(obj, value === obj.text ? undefined : value, gesture);
}

// stored is the pending label: undefined shows the caption stored in the report again.
function storeCaption(obj, stored, gesture) {
  if (stored === undefined) labels.delete(obj.id); else labels.set(obj.id, stored);
  const value = currentText(obj);
  const item = canvasItems.get(obj);
  if (item) {
    item.textContent = value;
    item.title = (obj.name || obj.kind) + (value ? " · " + value : "");
    if (!preview) item.classList.toggle("single-line", singleLine(obj));
  }
  const entry = outlineItems.get(obj);
  if (entry) {
    entry.textContent = outlineText(obj);
    entry.setAttribute("aria-label", objectLabel(obj));
  }
  const index = String(objectList.indexOf(obj));
  const option = [...byId("object-picker").options].find(choice => choice.value === index);
  if (option) option.textContent = objectLabel(obj);
  if (captionField?.obj === obj && captionField.input.isConnected) {
    if (captionField.input.value !== value) captionField.input.value = value;
    captionField.reset.disabled = !labels.has(obj.id);
  }
  notify(); updateActions(gesture);
}

let textEditCount = 0;
const textEditPrefix = Math.random().toString(36).slice(2);
window.addEventListener("blur", () => {
  // A workbench command can undo a caption while its tab is in the background.
  if (editorHost && textEdit) editorHost.endGesture(textEdit.gesture);
});

// Edit Text Object (Crystal Reports): edit the caption in place on the canvas, with no dialog.
// Every keystroke goes into the labels map at once, so the first change marks the report
// dirty and Save, Save All, a backup or Close always see the typed text. All changes of one
// session are one undo step. Ctrl+Enter or moving focus away ends the session, Escape puts
// back the caption the object had before it. Enter starts a new paragraph.
function editTextObject(obj, opener) {
  if (busy || preview || !layout || layout.legacyArchive || !isTextObject(obj) || !formatTargets.has(obj)) return;
  const item = canvasItems.get(obj);
  if (item?.tagName !== "BUTTON" || !item.isConnected) return;
  endTextEdit("commit", false);
  if (selected !== obj) select(obj);
  let hint = byId("inline-text-hint");
  if (!hint) {
    hint = element("span");
    hint.id = "inline-text-hint";
    hint.hidden = true;
    document.body.append(hint);
  }
  hint.textContent = obj.canEditParagraphs ? "Enter adds a line. Ctrl+Enter applies the text. Escape cancels."
    : "Enter applies the text. Escape cancels.";
  const editor = element(obj.canEditParagraphs ? "textarea" : "input", undefined, "inline-text-editor");
  editor.id = "inline-text-editor";
  editor.maxLength = 2048;
  editor.spellcheck = false;
  editor.setAttribute("aria-label", "Text of " + (obj.name || obj.kind));
  editor.setAttribute("aria-describedby", hint.id);
  editor.style.cssText = item.style.cssText;
  editor.style.color = getComputedStyle(item).color;
  editor.style.transform = "";
  editor.classList.toggle("single-line", item.classList.contains("single-line"));
  const original = currentText(obj);
  editor.value = original;
  // label is the pending label when the session started (undefined: the stored caption).
  // applied is the pending label that this session wrote last.
  const label = labels.get(obj.id);
  const session = {obj, item, editor, original, opener, layout, scope:byId("scope").value, label, applied:label,
    gesture:textEditPrefix + ":" + (++textEditCount)};
  textEdit = session;
  item.after(editor);
  item.style.visibility = "hidden";
  editor.addEventListener("input", () => applyTextEdit(session));
  editor.addEventListener("keydown", event => {
    const command = event.ctrlKey || event.metaKey;
    if (event.isComposing) {
      event.stopPropagation();
    } else if (command && !event.altKey && ["z", "y", "c", "x", "v"].includes(event.key.toLowerCase())) {
      // The focused text box owns Undo and the clipboard. A deferred workbench Copy can
      // otherwise read the next selection after the caption changes.
      event.stopPropagation();
    } else if (event.key === "Escape") {
      event.preventDefault(); event.stopPropagation();
      endTextEdit("cancel", true);
    } else if (event.key === "Enter" && (command || !obj.canEditParagraphs) && !event.altKey && !event.shiftKey) {
      event.preventDefault(); event.stopPropagation();
      endTextEdit("commit", true);
    } else if ((!command && !event.altKey && !/^F\d+$/.test(event.key)) || (event.shiftKey && event.key === "F10")) {
      // Keep editing keys (Delete, Enter, the menu key) away from the band and item handlers.
      // Shortcuts with Ctrl or Alt (Save, Undo) and function keys still reach the host.
      event.stopPropagation();
    }
  });
  editor.addEventListener("contextmenu", event => event.stopPropagation());
  editor.addEventListener("blur", () => {
    // The typed text is already in the edits. A blur because the window or the VS Code
    // workbench took focus (another tab, a dialog, Save All) keeps the box open.
    if (textEdit !== session || !document.hasFocus()) return;
    endTextEdit("commit", false);
    setTimeout(() => {
      const active = document.activeElement;
      if (document.hasFocus() && (!active || active === document.body) && item.isConnected) item.focus({preventScroll:true});
    });
  });
  // Focus after the menu key event has finished, so its Enter cannot reach the new field.
  setTimeout(() => {
    if (textEdit !== session) return;
    editor.focus({preventScroll:true});
    editor.select();
    editor.scrollIntoView({block:"nearest", inline:"nearest"});
  });
}

// The session still edits the item and the caption it opened on.
function textEditIsCurrent(session) {
  return !busy && !preview && layout === session.layout && byId("scope").value === session.scope
    && canvasItems.get(session.obj) === session.item && session.item.isConnected && labels.get(session.obj.id) === session.applied;
}

// Puts the text of the box into the labels map, as the sidebar field does for each keystroke.
function applyTextEdit(session) {
  if (textEdit !== session || !textEditIsCurrent(session)) return;
  const {obj, editor, original} = session;
  // A text area reports line breaks as LF. Text that is unchanged keeps its own breaks (CRLF),
  // and new breaks follow the convention of the caption.
  const typed = editor.value;
  const text = typed === original.replace(/\r\n?/g, "\n") ? original : original.includes("\r") ? typed.replace(/\n/g, "\r\n") : typed;
  const stored = text === original ? session.label : text === obj.text ? undefined : text;
  if (labels.get(obj.id) === stored) return;
  storeCaption(obj, stored, session.gesture);
  editor.classList.toggle("single-line", singleLine(obj));
  session.applied = stored;
}

// mode "commit" keeps the typed text, "cancel" (Escape) puts back the caption from before the
// session, also a blank one or one with CRLF line breaks, and "drop" (a rerender) leaves the
// edits as they are, because the typed text is already in them.
function endTextEdit(mode, restoreFocus) {
  const session = textEdit;
  if (!session) return;
  if (mode === "commit") applyTextEdit(session);
  textEdit = undefined;
  const {obj, item, editor, opener} = session;
  editor.remove();
  item.style.visibility = "";
  if (mode === "cancel" && textEditIsCurrent(session) && labels.get(obj.id) !== session.label) {
    storeCaption(obj, session.label, session.gesture);
    session.applied = session.label;
  }
  // The host can now drop the undo step of a session that ended where it started.
  if (editorHost) editorHost.endGesture?.(session.gesture); else endWebGesture(session.gesture);
  if (!restoreFocus || !document.hasFocus()) return;
  const target = opener?.isConnected && opener !== item && opener.offsetWidth ? opener : item;
  if (target.isConnected) target.focus({preventScroll:true});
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
  }, run.index);
}

function reportMenu(menu, selectedOpener, close) {
  const commands = [
    {label:"Set Print Date and Time…", available:() => !preview && !!docs.get("")?.printDateAndTime,
      open:() => openPrintDateAndTime(selectedOpener(), close)},
    {label:"Parameter Fields…", available:() => !preview && !!layout?.parameterDefinitions,
      open:() => { const opener = selectedOpener(); close(); openParameterFields(opener); }},
    {label:"New Running Total…", available:() => !preview && !!layout?.runningTotalOptions,
      open:() => { const opener = selectedOpener(); close(); openRunningTotal(opener); }}
  ];
  return attachReportMenu(menu, commands);
}

function openPrintDateAndTime(opener, close) {
  close();
  const root = docs.get("");
  if (busy || preview || !root?.printDateAndTime) return;
  const scope = byId("scope").value, id = selected?.id;
  const target = formatTargets.get(selected);
  const fromOutline = opener === outlineItems.get(selected);
  showPrintDateAndTime(root.printDateAndTime, async setting => {
    const current = () => {
      if (docs.get("")?.revision !== root.revision) throw new Error("The report changed. Reopen Set Print Date and Time.");
    };
    current();
    if (editorHost) await editorHost.setPrintDateAndTime(setting, {scope,id,...target});
    else await saveStructuralEdit({setPrintDateAndTime:setting}, scope, id, target, current);
  }, () => {
    const node = opener?.isConnected ? opener : fromOutline ? outlineItems.get(selected) : canvasItems.get(selected);
    (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
  });
}

// The web editor applies one structural edit with the pending edits, opens the result and keeps
// the selection: by its format index, which the edit keeps, or else by its ID.
async function saveStructuralEdit(mutation, scope, id, target, current) {
  if (busy) throw new Error("Wait for the current change to finish.");
  await operation(async () => {
    const response = await post("/api/save", file, design(), {}, mutation);
    const edited = new File([await response.blob()], file.name, {type:file.type});
    const model = await read(edited);
    current();
    if (model.revision === docs.get("")?.revision && !editCount()) return;
    let selectedId = id;
    if (target?.index != null) {
      let page = model;
      for (const step of scope.split("/").filter(Boolean)) page = page?.subreports.find(child => child.id.split("/").at(-1) === step)?.layout;
      selectedId = page?.sections.flatMap(s => s.objects).find(obj => obj.formatIndex === target.index)?.id ?? id;
    }
    setDocument(edited, model, selectedId, scope);
  }, error => { throw error; });
}

function openRunningTotal(opener) {
  if (busy || preview || !layout?.runningTotalOptions) return;
  const scope = byId("scope").value, revision = docs.get("")?.revision;
  const current = () => {
    if (docs.get("")?.revision !== revision || byId("scope").value !== scope || !docs.has(scope))
      throw new Error("The report changed. Reopen Create Running Total.");
  };
  let created;
  showNewRunningTotal({
    options:layout.runningTotalOptions, groups:layout.groups,
    canPlace:!!authoring && layout.sections.some(s => s.canInsert),
    save:async definition => {
      current();
      const total = {scope, ...definition}, id = selected?.id, target = formatTargets.get(selected);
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

// Field Explorer > Parameter Fields of the report or subreport on show.
function openParameterFields(opener, selectName, createNew = false) {
  if (busy || preview || !layout?.parameterDefinitions) return;
  const scope = byId("scope").value;
  const name = scope ? byId("scope").selectedOptions[0]?.textContent : "";
  const page = () => docs.get(scope);
  refreshParameterFields = showParameterFields({
    title: name ? "Parameter Fields · " + name : "Parameter Fields",
    read: () => ({revision:docs.get("")?.revision, definitions:page()?.parameterDefinitions ?? [], canCreate:!!page()?.canCreateParameter,
      reason:page()?.parameterReadOnlyReason}),
    save: (change, revision) => setParameter({scope, ...change}, revision),
    restoreFocus: chosen => {
      refreshParameterFields = undefined;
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
  const id = keep ? selected?.id : undefined, target = keep ? formatTargets.get(selected) : undefined;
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
    if (!preview && obj.formulaOrdinal != null) add("Edit Formula…", () => openWorkshop(obj,opener));
    if (!preview && isTextObject(obj)) add("Edit Text Object", () => editTextObject(obj,opener));
    if (obj.subreportId) add("Edit Subreport", () => editSubreport(obj));
    add(formatCaption(obj), () => openFormat(obj,opener));
    if (obj.subreportId) add("Change Subreport Links…", () => openSubreportLinks(obj,opener));
    if (obj.hasChartExpert) add("Chart Expert…", () => openFormat(obj,opener,"Chart Expert"));
    if (obj.crossTab) add("Cross-Tab Expert…", () => openFormat(obj,opener,"Cross-Tab Expert"));
  });
}

function showPropertyMenu(event, obj, opener, populate, textElement) {
  event.preventDefault(); event.stopPropagation(); select(obj, false, textElement);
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

function openWorkshop(placement, opener) {
  if (busy || placement && (preview || placement !== selected)) return;
  const dialog = byId("script-dialog"), list = byId("script-list"), form = byId("script-form");
  const name = byId("script-name"), syntax = byId("script-syntax"), type = byId("script-type"), source = byId("script-text");
  const nulls = byId("script-nulls");
  const status = byId("script-status"), scope = byId("scope").value;
  let revision = docs.get("").revision;
  const scripts = new Map((layout.scripts ?? []).map(s => [String(s.ordinal), s]));
  const initial = placement && String(placement.formulaOrdinal);
  if (placement && scripts.get(initial)?.kind !== "Formula field") return;
  const fromOutline = placement && opener === outlineItems.get(placement);
  const drafts = new Map();
  let active, components, submitting = false;
  function populate() {
    const report = docs.get(scope);
    components = createFormulaComponents(source, docs.get("").formulaVocabulary, report.formulaReferences);
    byId("script-components").replaceChildren(components.panel);
    list.replaceChildren();
    scripts.clear();
    if (report.canCreateScript) {
      list.add(new Option("New formula field", "new"));
      list.add(new Option("New custom function", "function"));
    }
    for (const script of report.scripts ?? []) {
      const id = String(script.ordinal);
      scripts.set(id, script);
      const title = script.kind === "Formula field" ? "@" + script.name : script.kind === "Custom function" ? script.name + "()" : script.kind === "Formatting" ? script.name + " (" + id + ")" : script.kind;
      list.add(new Option(title, id));
    }
  }
  function values() {
    const script = {name:name.value, syntax:syntax.value, resultType:type.value, text:source.value};
    if (!nulls.disabled) script.defaultValuesForNulls = nulls.value === "default";
    return script;
  }
  function refreshComponents() {
    const script = scripts.get(active);
    components.update(syntax.value, script?.kind ?? (active === "function" ? "Custom function" : "Formula field"), name.value);
  }
  function selectScript() {
    if (active != null) drafts.set(active, values());
    active = list.value;
    const script = scripts.get(active), draft = drafts.get(active) ?? script;
    name.value = draft?.name ?? "";
    name.readOnly = !!script;
    syntax.value = draft?.syntax ?? "Crystal";
    syntax.disabled = script?.kind.endsWith("selection") ?? false;
    type.value = draft?.resultType ?? "Auto";
    type.disabled = active === "function" || !!script && script.kind !== "Formula field";
    nulls.disabled = active !== "new" && typeof script?.defaultValuesForNulls !== "boolean";
    nulls.closest("label").hidden = nulls.disabled;
    nulls.value = draft?.defaultValuesForNulls ? "default" : "exception";
    source.value = draft?.text ?? (active === "function" ? "Function (NumberVar value)\nvalue" : "");
    status.textContent = "";
    refreshComponents();
  }
  syntax.onchange = refreshComponents;
  async function submit(action) {
    if (submitting || !form.reportValidity()) return;
    const script = {scope, ...values()};
    if (scripts.has(active)) script.ordinal = Number(active);
    if (active === "function") script.kind = "Custom function";
    submitting = true;
    form.inert = true;
    status.textContent = "";
    try {
      if (docs.get("").revision !== revision) throw new Error("The report changed. Reopen the workshop before applying this draft.");
      if (action === "check") {
        status.textContent = editorHost ? await editorHost.checkScript(script)
          : await (await post("/api/check-script", file, null, {script:JSON.stringify(script)})).json();
      } else {
        const stored = scripts.get(active);
        const unchanged = stored && stored.name === script.name && stored.syntax === script.syntax && stored.resultType === script.resultType
          && (stored.defaultValuesForNulls ?? undefined) === script.defaultValuesForNulls && stored.text.replace(/\r\n?/g, "\n") === script.text;
        if (!unchanged) {
          if (editorHost) await editorHost.setScript(script);
          else {
            const response = await post("/api/save", file, design(), {}, {setScript:script});
            const edited = new File([await response.blob()], file.name, {type:file.type});
            setDocument(edited, await read(edited), undefined, scope);
          }
        }
        const savedMessage = "Saved “" + script.name + "” to the report.";
        if (action === "close") {
          dialog.close();
          notify(savedMessage);
        } else {
          revision = docs.get("").revision;
          const kind = stored?.kind ?? script.kind ?? "Formula field";
          drafts.delete(active);
          active = undefined;
          populate();
          const saved = [...scripts.values()].find(s => script.ordinal != null ? s.ordinal === script.ordinal : s.name === script.name && s.kind === kind);
          if (saved) list.value = String(saved.ordinal);
          selectScript();
          status.textContent = savedMessage;
        }
      }
    } catch (error) { status.textContent = error.message; }
    finally {
      form.inert = false;
      submitting = false;
      if (dialog.open) source.focus();
    }
  }
  populate();
  if (placement) list.value = initial;
  selectScript();
  list.onchange = selectScript;
  form.oninput = () => { status.textContent = ""; };
  byId("script-check").onclick = () => submit("check");
  byId("script-save").onclick = () => submit("save");
  form.onkeydown = e => {
    if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === "s") {
      e.preventDefault(); e.stopPropagation(); void submit("save");
    }
  };
  byId("script-close").onclick = () => dialog.close();
  dialog.oncancel = e => { if (submitting) e.preventDefault(); };
  dialog.onclose = () => {
    if (!placement || scope !== byId("scope").value) return;
    const current = objectList.find(o => o.formatIndex === placement.formatIndex && o.formulaOrdinal === placement.formulaOrdinal);
    if (!current) return;
    select(current);
    const node = (fromOutline ? outlineItems : canvasItems).get(current);
    (node?.offsetWidth ? node : byId("object-picker")).focus({preventScroll:true});
  };
  form.onsubmit = e => { e.preventDefault(); void submit("close"); };
  dialog.showModal();
  (active === "new" ? name : source).focus();
}
byId("formula-workshop").onclick = () => openWorkshop();

async function read(input) {
  if (input.size > 16 * 1024 * 1024) throw new Error("Choose a report of 16 MiB or less.");
  return (await post("/api/open", input)).json();
}

function setDocument(input, model, selectId, scope = "", changes = {}, selectName, pictureIndex, textElement) {
  delete byId("row-preview").dataset.row;
  file = input;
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
  byId("filename").textContent = file.name;
  document.title = file.name + " · RptStudio";
  showScope(docs.has(scope) ? scope : "", selectId, selectName, pictureIndex, textElement);
  refreshParameterFields?.();
}
function showScope(id, selectId, selectName, pictureIndex, textElement) {
  rowPreview = undefined;
  byId("scope").value = id;
  layout = docs.get(id);
  for (const mode of ["design","preview","row-preview"]) byId(mode).disabled = !!layout.legacyArchive;
  renderReport();
  const groups = layout.groups ?? [];
  const target = pictureIndex != null ? objectList.find(obj => obj.databasePictureIndex === pictureIndex)
    : selectName ? objectList.find(obj => obj.name === selectName)
    : objectList.find(obj => obj.id === selectId) ?? groups.find(group => group.id === selectId) ?? layout.sections.find(section => section.id === selectId);
  select(target ?? objectList.find(obj => obj.editable) ?? objectList[0] ?? groups[0], false, textElement);
  if (!busy && selectName && selected?.name === selectName) canvasItems.get(selected)?.focus({preventScroll:true});
  updateActions();
}
byId("scope").onchange = e => showScope(e.target.value);

byId("open").onclick = () => byId("file").click();
byId("file").onchange = event => {
  const input = event.target.files[0];
  event.target.value = "";
  if (!input || (hasWebChanges() && !confirm("Discard the unsaved changes and open another report?"))) return;
  operation(async () => openWebDocument(input, await read(input)));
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
  savedWebRevision = verified.revision;
  webState = undefined;
  setDocument(saved, verified, selected?.id, byId("scope").value);
  notify("Downloaded " + saved.name + ". The edited copy is open.");
});

window.addEventListener("beforeunload", event => {
  if (!editorHost && hasWebChanges()) { event.preventDefault(); event.returnValue = ""; }
});

function setMode(isPreview) {
  if (!isPreview) rowPreview = undefined;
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
byId("preview").onclick = () => { rowPreview = undefined; setMode(true); notify(); };
byId("row-preview").onclick = () => {
  const dialog = element("dialog"), heading = element("h2","Preview a row"), input = element("textarea"), label = element("label","JSON row");
  input.rows = 7; input.cols = 50; input.maxLength = 256 * 1024; input.value = byId("row-preview").dataset.row || "{}";
  label.append(input);
  const hint = element("p",'Use report field names, such as {"Orders.Amount": 20, "?ShowPrices": true}.');
  const apply = element("button","Calculate row"), cancel = element("button","Cancel"), error = element("p");
  cancel.onclick = () => dialog.close();
  apply.onclick = async () => {
    const scope = byId("scope").value, active = layout;
    apply.disabled = true;
    try {
      const data = input.value;
      const result = editorHost ? await editorHost.row(scope,data)
        : await (await post("/api/preview-row", file, design(), {id:scope,data})).json();
      if (layout === active) {
        byId("row-preview").dataset.row = data;
        rowPreview = result; setMode(true);
        notify(result.diagnostics.join("\n"), result.diagnostics.length > 0);
      }
      dialog.close();
    } catch (e) { error.textContent = e.message; } finally { apply.disabled = false; }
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
byId("zoom").onchange = sizeSheet;
byId("object-picker").onchange = e => {
  const value = e.target.value;
  select(value.startsWith("group:") ? layout.groups.find(group => group.id === value.slice(6))
    : value.startsWith("section:") ? layout.sections.find(sec => sec.id === value.slice(8))
    : objectList[Number(value)], true);
};

function sizeSheet() {
  if (!layout) return;
  const scroll = byId("scroll"), sheet = byId("sheet"), sizer = byId("sizer");
  const style = getComputedStyle(scroll);
  const available = scroll.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
  const zoom = byId("zoom").value;
  // Reflow the read-only archive sheet before reducing text below its normal size.
  if (layout.legacyArchive) sheet.style.width = (zoom === "fit" ? clamp(Math.floor(available), 240, 460) : 460) + "px";
  const scale = zoom === "fit" ? Math.min(1, available / sheet.offsetWidth) : Number(zoom);
  sheet.style.transform = "scale(" + scale + ")";
  sizer.style.width = Math.ceil(sheet.offsetWidth * scale) + "px";
  sizer.style.height = Math.ceil(sheet.offsetHeight * scale) + "px";
}
new ResizeObserver(sizeSheet).observe(byId("scroll"));

function renderReport() {
  // A rerender replaces the item and may replace its object. Close an open caption edit
  // without applying it again to whatever the new layout puts there. Its text is already
  // in the edits, unless the host has just undone it.
  endTextEdit("drop", false);
  const tree = byId("tree"), sheet = byId("sheet"), picker = byId("object-picker");
  tree.replaceChildren(); sheet.replaceChildren(); picker.replaceChildren();
  sheet.classList.toggle("archive-sheet", !!layout.legacyArchive);
  canvasItems.clear(); outlineItems.clear(); sectionsByObject.clear(); formatTargets.clear(); parameterItems.clear(); databaseFieldItems.clear();
  objectList.length = 0;
  authoring?.reset(layout, byId("scope").value, preview);
  if (layout.legacyArchive) {
    sheet.append(element("h3", "Legacy Crystal report"), element("p", "This pre-Unicode archive opens for inspection. Saving a copy preserves its original format."));
    const summary = layout.legacyArchive.layout;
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
    const evaluated = rowPreview?.sections[sectionIndex];
    const hidden = evaluated?.hidden ?? section.suppressed;
    const bandBg = evaluated?.background ?? section.backColor;
    if (bandBg) band.style.backgroundColor = bandBg;
    if (!preview || !hidden) {
      const bandTitle = element("h3", section.name + (section.suppressed ? " (suppressed)" : ""), "bandname");
      sheet.append(bandTitle, band);
      canvasItems.set(reportGroup ?? section, bandTitle);
      bindPropertyMenu(bandTitle, section, sectionIndex);
    }
    const height = Math.max(section.heightTwips, ...section.objects.map(obj => {
      const bounds = boundsOf(obj);
      return bounds.top + (obj.stroke?.endSection > sectionIndex ? 0 : bounds.height);
    }));
    const bandHeight = preview && hidden ? 0 : clamp(height / 15, preview ? 0 : 12, 6000);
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
      const item = element(preview ? "span" : "button", value?.text ?? currentText(obj), "item " + obj.kind.toLowerCase().replaceAll(" ", "-"));
      const show = !preview || !(value?.hidden ?? obj.suppressed);
      if (!preview) {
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
        width: Math.max(1, b.width / 15) + "px", height: Math.max(1, b.height / 15) + "px",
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
      if (fx.VerticalAlignment) { item.style.alignContent = {Middle:"center",Bottom:"end",Top:"start"}[fx.VerticalAlignment]; }
      if (fx.Underline != null || fx.Strikeout != null) item.style.textDecoration = [
        (fx.Underline == null ? font?.underline ?? obj.underline : fx.Underline === "true") && "underline",
        (fx.Strikeout == null ? font?.strikeout : fx.Strikeout === "true") && "line-through"].filter(Boolean).join(" ") || "none";
      for (const side of ["Left","Right","Top","Bottom"]) if (fx[side+"Line"]) {
        item.style["border"+side+"Style"] = fx[side+"Line"].toLowerCase();
        item.style["border"+side+"Width"] = "1px";
      }
      if (fx.BorderColor) item.style.borderColor = fx.BorderColor;
      if (value?.color) item.style.color = value.color;
      if (value?.background) item.style.backgroundColor = value.background;
      if (value?.bold != null) item.style.fontWeight = value.bold ? "bold" : "normal";
      if (value?.italic != null) item.style.fontStyle = value.italic ? "italic" : "normal";
      if (obj.gridId) {
        const host = section.objects.find(o => o.id === obj.gridId);
        item.classList.toggle("grid-cell", !!(grids.get(obj.gridId) ?? host?.crossTab?.options)?.showGrid);
        entry.classList.add("cell-entry");
      }
      if (show && (!preview || !hidden) && obj.stroke?.endSection > sectionIndex && obj.stroke.endSection < layout.sections.length)
        spanning.push({item, obj, box:b, first:sectionIndex, rowFill:value?.background});
      else if (obj.stroke) paintShape(item, obj, b, value?.background);
      if (obj.pictureId != null && layout.pictures[obj.pictureId]?.dataUrl) {
        const picture = element("img");
        picture.alt = obj.name || "Embedded picture";
        picture.src = layout.pictures[obj.pictureId].dataUrl;
        item.replaceChildren(picture);
      }
      if (!preview && obj.textElements?.length) {
        item.replaceChildren();
        let paragraph = 0;
        for (const run of obj.textElements) {
          while (paragraph < run.paragraph) { item.append(document.createElement("br")); paragraph++; }
          const span = element("span", run.text);
          span.dataset.textElement = String(run.index);
          span.style.fontFamily = run.font.family;
          span.style.fontSize = run.font.size + "pt";
          span.style.fontWeight = run.font.bold ? "bold" : "normal";
          span.style.fontStyle = run.font.italic ? "italic" : "normal";
          span.style.textDecoration = [run.font.underline && "underline",run.font.strikeout && "line-through"].filter(Boolean).join(" ") || "none";
          if (run.color) span.style.color = run.color;
          span.oncontextmenu = e => textElementMenu(e, obj, run, item);
          item.append(span);
        }
        item.style.textDecoration = "none";
      }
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
  if (databaseFields.length) tree.append(databaseFieldOutline(databaseFields));
  if (layout.parameterDefinitions) tree.append(parameterOutline(layout.parameterDefinitions));
  if (layout.runningTotalOptions || layout.runningTotals?.length) tree.append(runningTotalOutline());
  if (layout.recordSorts) tree.append(recordSortOutline(layout.recordSorts));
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

function databaseFieldOutline(sources) {
  const group = element("details", undefined, "database-outline");
  const heading = element("summary", "Database Fields");
  heading.append(element("span", String(sources.length)));
  group.append(heading);
  const {tables, ungrouped} = groupDatabaseFields(sources);
  const makeLeaf = entry => {
    const item = element("button", entry.field, "database-field-item");
    item.type = "button";
    item.dataset.source = entry.source;
    item.setAttribute("aria-label", entry.source);
    item.setAttribute("aria-pressed", "false");
    item.title = entry.source + " · Select to place in a section";
    item.onclick = () => authoring.selectDatabaseField(entry.source);
    databaseFieldItems.set(entry.source, item);
    return item;
  };
  for (const {table, fields} of tables) {
    const tableGroup = element("details", undefined, "database-table");
    const tableHeading = element("summary");
    tableHeading.title = table;
    tableHeading.append(element("span", table, "database-table-name"), element("span", String(fields.length), "database-table-count"));
    tableGroup.append(tableHeading);
    tableGroup.open = tables.length === 1 && ungrouped.length === 0;
    const list = element("div", undefined, "database-fields-list");
    for (const entry of fields) list.append(makeLeaf(entry));
    tableGroup.append(list);
    group.append(tableGroup);
  }
  for (const entry of ungrouped) group.append(makeLeaf(entry));
  return group;
}

function runningTotalOutline() {
  const group = element("details"), heading = element("summary", "Running Total Fields");
  heading.append(element("span", String(layout.runningTotals.length)));
  group.append(heading);
  group.open = true;
  if (layout.runningTotalOptions) {
    const create = element("button", "New running total…", "running-total-new");
    create.type = "button";
    create.setAttribute("aria-haspopup", "dialog");
    create.disabled = preview;
    create.onclick = () => openRunningTotal(create);
    group.append(create);
  }
  const placeable = new Set(authoring && !preview && layout.sections.some(s => s.canInsert)
    ? layout.reportFields.filter(f => f.kind === "Running total").map(f => f.source) : []);
  for (const {name, field, function:kind} of layout.runningTotals) {
    const source = "#" + name, canPlace = placeable.has(source);
    const item = canPlace ? element("button", source) : element("span", source, "running-total-label");
    const label = layout.runningTotalOptions?.functions.find(f => f.name === kind)?.label ?? kind;
    item.title = source + " · " + label + " · " + field;
    if (canPlace) {
      item.title += " · Select to place in a section";
      item.type = "button";
      item.onclick = () => authoring.selectRunningTotal(source);
    }
    group.append(item);
  }
  return group;
}

// Read only: the sort keys this scope's design defines, groups first by level, then record sorts in stored order.
const sortKinds = {Group:"Group", Summary:"Summary", Database:"Database field", Formula:"Formula", Record:"Record sort"};
function recordSortOutline({keys, unreadable}) {
  const group = element("details", undefined, "record-sort-outline"), heading = element("summary", "Sort Order");
  heading.append(element("span", String(keys.length)));
  group.append(heading);
  group.open = true;
  const note = element("p", "Saved rows may have a different order.", "record-sort-note");
  note.id = "record-sort-note";
  const list = element("ol", undefined, "record-sort-list");
  list.tabIndex = 0;
  list.setAttribute("aria-label", "Sort keys in priority order");
  list.setAttribute("aria-describedby", note.id);
  for (const {kind, field, direction, rankedBy} of keys) {
    const item = element("li");
    const order = [direction ?? "Unknown direction", sortKinds[kind] ?? kind].join(" · ");
    item.append(element("strong", field), element("div", order));
    if (rankedBy) item.append(element("div", "Ranked by " + rankedBy));
    item.title = [field, order, rankedBy].filter(Boolean).join(" · ");
    list.append(item);
  }
  group.append(note);
  if (keys.length) group.append(list);
  if (unreadable) group.append(element("p", `Could not read ${unreadable} stored sort ${unreadable === 1 ? "entry" : "entries"}.`, "record-sort-note"));
  return group;
}

// The Field Explorer's Parameter Fields node: each entry opens Parameter Fields with it selected.
// Like the other authoring commands, it works in Design.
function parameterOutline(definitions) {
  const group = element("details", undefined, "parameter-outline");
  const heading = element("summary", "Parameter Fields");
  heading.append(element("span", String(definitions.length)));
  group.append(heading);
  // Open also when empty, so New parameter… shows.
  group.open = true;
  parameterItems.set("", heading);
  for (const entry of definitions) {
    const name = entry.definition.name;
    const item = element("button", name);
    item.type = "button";
    item.title = "Parameter field · " + name;
    item.setAttribute("aria-haspopup", "dialog");
    item.disabled = preview;
    item.onclick = () => openParameterFields(item, name);
    parameterItems.set(name, item);
    group.append(item);
  }
  const create = element("button", "New parameter…", "parameter-new");
  create.type = "button";
  create.setAttribute("aria-haspopup", "dialog");
  create.disabled = preview || !layout.canCreateParameter;
  create.title = layout.canCreateParameter ? "Create a parameter field" : layout.parameterReadOnlyReason ?? "";
  create.onclick = () => openParameterFields(create, undefined, true);
  group.append(create);
  return group;
}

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
    const rising = stroke.rising && !isDiagonal(obj);
    shape.setAttribute("y1", rising ? "100%" : "0"); shape.setAttribute("y2", !rising && b.height ? "100%" : "0");
  }
  const hairline = isDiagonal(obj) && (pattern === 3 || pattern === 4);
  const width = hairline ? 0.65 : Math.max(0.65, (pending?.widthTwips ?? stroke.twips)/15);
  shape.setAttribute("stroke", pattern === 0 ? "none" : pending?.color ?? stroke.color ?? "black");
  shape.setAttribute("stroke-width", width);
  if (pattern === 3) shape.setAttribute("stroke-dasharray", (4 * width) + " " + (2 * width));
  if (pattern === 4) shape.setAttribute("stroke-dasharray", width + " " + (2 * width));
  if (obj.kind === "Line" && !preview) {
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
  if (obj.crossTab.measures.length > 1) {
    const label = element("label", "Preview summaries"), select = element("select");
    label.htmlFor = select.id = "grid-preview-summaries";
    const names = obj.crossTab.measures.map(m => m.label);
    names.forEach((name, index) => select.add(new Option(name, String(index))));
    select.add(new Option("All summaries", "all"));
    select.value = previewSummaries.get(obj) ?? "0";
    select.onchange = () => previewSummaries.set(obj, select.value);
    const field = element("div", undefined, "grid-preview-choice");
    field.append(label, select); panel.append(field);
  }
  const choice = () => previewSummaries.get(obj) ?? "0";
  const choose = element("input"); choose.type = "file"; choose.accept = ".json"; choose.hidden = true;
  const button = element("button","Preview with JSON data…");
  button.onclick = () => editorHost
    ? operation(async () => showGrid(await editorHost.preview(obj.id, choice() === "all" ? null : Number(choice()))))
    : choose.click();
  choose.onchange = () => operation(async () => {
    const input = choose.files[0]; if (!input) return;
    choose.value = "";
    if (input.size > 256 * 1024) throw new Error("Choose a JSON file of 256 KiB or less.");
    const data = await (await post("/api/preview-grid", file, design(), {id:obj.id,data:await input.text(),measure:choice()})).json();
    showGrid(data);
  });
  function showGrid(data) {
    if (!data || selected !== obj) return;
    const dialog = element("dialog"), table = element("table"), header = element("tr");
    data.headers.forEach(h => header.append(element("th",h))); table.append(header);
    data.rows.forEach(r => { const tr=element("tr"); r.forEach(v=>tr.append(element("td",v))); table.append(tr); });
    const close = element("button","Close"); close.onclick = () => dialog.close();
    dialog.append(element("h2","Cross-tab preview"),table,close); document.body.append(dialog);
    dialog.onclose = () => dialog.remove(); dialog.showModal();
  }
  properties.append(panel, choose, button);
}

function addSuppressInspector(obj, properties, summary) {
  const active = () => suppressFormulas.get(obj.id) ?? obj.suppressFormula ?? "";
  const panel = element("fieldset", undefined, "suppress-settings");
  panel.append(element("legend", "Suppress formula (" + obj.suppressSyntax + ")"));
  const label = element("label", "Suppress formula"), input = element("textarea");
  label.htmlFor = input.id = "suppress-formula";
  input.rows = 3; input.maxLength = 65534; input.value = active();
  const apply = element("button", "Apply suppress formula"); apply.type = "button";
  const reset = element("button", "Revert formula", "revert"); reset.type = "button";
  reset.disabled = !suppressFormulas.has(obj.id);
  const error = element("p", "", "suppress-error"); error.setAttribute("role", "alert");
  const sync = () => {
    summary.textContent = "Suppress when (" + obj.suppressSyntax + "): " + active();
    reset.disabled = !suppressFormulas.has(obj.id);
  };
  apply.onclick = async () => {
    apply.disabled = true; error.textContent = "";
    try {
      const normalized = editorHost ? await editorHost.checkSuppress(obj.id, input.value)
        : await (await post("/api/check-suppress", file, null, {id:obj.id, formula:input.value})).json();
      if (selected !== obj) return;
      input.value = normalized;
      if (normalized === obj.suppressFormula) suppressFormulas.delete(obj.id);
      else suppressFormulas.set(obj.id, normalized);
      sync(); updateActions();
    } catch (e) {
      if (selected === obj) error.textContent = e.message;
    } finally {
      apply.disabled = false;
    }
  };
  reset.onclick = () => {
    suppressFormulas.delete(obj.id);
    input.value = obj.suppressFormula ?? "";
    error.textContent = "";
    sync(); updateActions(); input.focus();
  };
  panel.append(label, input, apply, reset, error);
  properties.append(panel);
}

function addFormatRuleInspector(rule, properties, owner) {
  const active = () => formatFormulas.get(rule.id) ?? rule.formula;
  const panel = element("fieldset", undefined, "suppress-settings format-rule");
  panel.dataset.property = rule.property;
  panel.append(element("legend", rule.label + " formula (" + rule.syntax + ")"));
  const summary = element("p", rule.label + " (" + rule.syntax + "): " + active(), "binding-detail format-summary");
  const label = element("label", rule.label + " formula"), input = element("textarea");
  label.htmlFor = input.id = "format-formula-" + rule.property;
  input.rows = 3; input.maxLength = 65534; input.value = active();
  const apply = element("button", "Apply " + rule.label.toLowerCase()); apply.type = "button";
  const reset = element("button", "Revert " + rule.label.toLowerCase(), "revert"); reset.type = "button";
  reset.disabled = !formatFormulas.has(rule.id);
  const error = element("p", "", "suppress-error format-error"); error.setAttribute("role", "alert");
  const sync = () => {
    summary.textContent = rule.label + " (" + rule.syntax + "): " + active();
    reset.disabled = !formatFormulas.has(rule.id);
  };
  apply.onclick = async () => {
    apply.disabled = true; error.textContent = "";
    try {
      const normalized = editorHost ? await editorHost.checkFormat(rule.id, input.value)
        : await (await post("/api/check-format", file, null, {id:rule.id, formula:input.value})).json();
      if (selected !== owner) return;
      input.value = normalized;
      if (normalized === rule.formula) formatFormulas.delete(rule.id);
      else formatFormulas.set(rule.id, normalized);
      sync(); updateActions();
    } catch (e) {
      if (selected === owner) error.textContent = e.message;
    } finally {
      apply.disabled = false;
    }
  };
  reset.onclick = () => {
    formatFormulas.delete(rule.id);
    input.value = rule.formula;
    error.textContent = "";
    sync(); updateActions(); input.focus();
  };
  panel.append(summary, label, input, apply, reset, error);
  properties.append(panel);
}

function addDrawingDestination(obj, properties) {
  const panel = element("fieldset", undefined, "drawing-settings");
  panel.append(element("legend", "Drawing destination"));
  const first = layout.sections.findIndex(section => section.objects.includes(obj));
  const section = element("select"), sectionLabel = element("label", "End section");
  for (let i = first; i < layout.sections.length && i <= 32767; i++) {
    const option = element("option", (i + 1) + ". " + layout.sections[i].name);
    option.value = i;
    section.append(option);
  }
  const originalSection = obj.stroke.endSection ?? first;
  section.value = originalSection;
  sectionLabel.append(section);
  const offset = element("input"), offsetLabel = element("label", "End offset (twips)");
  offset.type = "number"; offset.min = 0; offset.max = 2147483647; offset.step = 1; offset.required = true;
  const b = boundsOf(obj);
  const originalBottom = obj.endpoint.y + b.top - obj.bounds.top + b.height - obj.bounds.height;
  offset.value = originalBottom;
  offsetLabel.append(offset);
  const apply = element("button", "Apply drawing destination");
  apply.type = "button";
  apply.onclick = () => {
    if (!offset.reportValidity()) return;
    const target = Number(section.value), bottom = offset.valueAsNumber;
    if (target === originalSection && bottom === originalBottom) return;
    operation(() => editorHost.setDrawingDestination({id:obj.id, section:target, bottomTwips:bottom}));
  };
  panel.append(sectionLabel, offsetLabel, apply);
  properties.append(panel);
}

function openSubreportLinks(obj, opener) {
  if (busy || !obj.subreportId) return;
  const scope = byId("scope").value, index = obj.formatIndex, revision = docs.get("").revision;
  const fromOutline = opener === outlineItems.get(obj);
  showSubreportLinks(layout, obj, preview, async changes => {
    if (revision !== docs.get("").revision) throw new Error("The report changed. Reopen Subreport Links.");
    if (editorHost) await editorHost.setSubreportLinks(changes,{scope,index});
    else {
      const response = await post("/api/save",file,design(),{},{setSubreportLinks:changes});
      const edited = new File([await response.blob()],file.name,{type:file.type});
      setDocument(edited, await read(edited), undefined, scope);
      select(objectList.find(o => o.formatIndex === index));
    }
  }, () => {
    const node = fromOutline ? outlineItems.get(selected) : canvasItems.get(selected);
    (node?.offsetWidth ? node : byId("object-picker"))?.focus({preventScroll:true});
  });
}

function addDrawingInspector(obj, properties) {
  const style = drawingStyles.get(obj.id) ?? obj.drawingStyle;
  const panel = element("fieldset", undefined, "drawing-settings");
  panel.append(element("legend", "Drawing style"));
  const field = (name, input) => {
    const label = element("label", name);
    label.append(input); panel.append(label);
    return input;
  };
  const pattern = field("Line pattern", element("select"));
  const diagonal = isDiagonal(obj);
  for (const [index, name] of ["None", "Solid", "Double", "Dashed", "Dotted"].entries()) {
    if (diagonal && (index === 0 || index === 2)) continue;
    const option = element("option", diagonal && index === 1 ? "Single" : name);
    option.value = index; pattern.append(option);
  }
  pattern.value = style.pattern;
  const width = field("Width (twips)", element("input"));
  width.type = "number"; width.min = 0; width.max = 2147483647; width.step = 1; width.required = true; width.value = style.widthTwips;
  if (diagonal) {
    pattern.required = true;
    let singleWidth = style.widthTwips;
    pattern.onchange = () => {
      if (!width.disabled) singleWidth = width.value;
      width.disabled = pattern.value === "3" || pattern.value === "4";
      width.value = width.disabled ? 0 : singleWidth;
    };
    pattern.onchange();
    panel.append(element("p", "SAP’s designer may straighten this line. Dashed and dotted lines print at width 0."));
  }
  const color = field("Line color", element("input"));
  color.type = "color"; color.value = style.color;
  let fill;
  if (obj.kind === "Box") {
    fill = field("Fill (blank for none)", element("input"));
    fill.maxLength = 7; fill.pattern = "#[0-9a-fA-F]{6}"; fill.placeholder = "#RRGGBB"; fill.value = style.fill ?? "";
  }
  const apply = element("button", "Apply drawing style"); apply.type = "button";
  apply.onclick = () => {
    if (!pattern.reportValidity() || !width.reportValidity() || (fill && !fill.reportValidity())) return;
    const next = {pattern:Number(pattern.value), widthTwips:Number(width.value), color:color.value.toUpperCase(), fill:fill?.value.toUpperCase() || null};
    if (Object.keys(next).every(key => next[key] === obj.drawingStyle[key])) drawingStyles.delete(obj.id);
    else drawingStyles.set(obj.id, next);
    renderReport(); select(obj); updateActions();
  };
  panel.append(apply); properties.append(panel);
}

function addFontInspector(obj, properties) {
  const font = fonts.get(obj.id) ?? obj.font;
  const panel = element("fieldset", undefined, "font-settings");
  panel.append(element("legend", "Font"));
  const family = element("input"), choices = element("datalist"), size = element("input");
  choices.id = "report-fonts";
  const families = new Set(["Arial", "Calibri", "Cambria", "Courier New", "Georgia", "Segoe UI", "Tahoma", "Times New Roman", "Verdana", font.family]);
  for (const section of layout.sections) for (const object of section.objects) if (object.fontName) families.add(object.fontName);
  for (const name of [...families].sort()) { const option = element("option"); option.value = name; choices.append(option); }
  family.setAttribute("list", choices.id); family.maxLength = 128; family.value = font.family;
  size.type = "number"; size.min = 1; size.max = 255; size.step = obj.wholePointFont ? 1 : .05; size.value = font.size;
  const add = (name, input) => { const label = element("label", name); label.append(input); panel.append(label); };
  add("Font family", family); panel.append(choices); add("Size in points", size);
  const styles = {};
  for (const [key, name] of Object.entries({bold:"Bold", italic:"Italic", underline:"Underline", strikeout:"Strikethrough"})) {
    const input = element("input"); input.type = "checkbox"; input.checked = font[key]; styles[key] = input; add(name,input);
  }
  const apply = element("button","Apply font");
  apply.onclick = () => {
    if (!family.value.trim() || !size.value || !size.reportValidity()) return;
    const next = {family:family.value.trim(), size:Number(size.value)};
    for (const [key, input] of Object.entries(styles)) next[key] = input.checked;
    if (Object.keys(next).every(k=>next[k]===obj.font[k])) fonts.delete(obj.id); else fonts.set(obj.id,next);
    renderReport(); select(obj); updateActions();
  };
  panel.append(apply); properties.append(panel);
}

function addGroupSummary(properties, group) {
  const panel = element("fieldset", undefined, "drawing-settings");
  panel.append(element("legend", "Group summary"));
  const operationLabel = element("label", "Summary function"), functionSelect = element("select");
  const fieldLabel = element("label", "Summary field"), field = element("select");
  const sources = layout.summarySources;
  for (const fn of layout.summaryFunctions) {
    const option = element("option", fn.label);
    option.value = fn.name;
    functionSelect.append(option);
  }
  const refreshFields = () => {
    const previous = field.value;
    field.replaceChildren();
    const fn = layout.summaryFunctions[functionSelect.selectedIndex];
    for (const source of sources.filter(s => s.numeric || !fn.numericOnly))
      field.append(element("option", source.source));
    if (Array.from(field.options).some(o => o.value === previous)) field.value = previous;
  };
  functionSelect.onchange = refreshFields;
  refreshFields();
  operationLabel.append(functionSelect);
  fieldLabel.append(field);
  const add = element("button", "Add summary");
  add.type = "button";
  add.onclick = () => operation(() => editorHost.insertSummary({groupId:group.id, field:field.value, function:functionSelect.value}));
  panel.append(operationLabel, fieldLabel, add);
  properties.append(panel);
}

function showGroup(properties, group) {
  properties.append(element("h3", "Group by " + group.field));
  if (group.canEditInterval) {
    const label = element("label", "Calendar interval"), interval = element("select");
    interval.id = "group-calendar-interval";
    label.htmlFor = interval.id;
    for (const name of layout.groupDateIntervals) interval.append(new Option(name, name));
    interval.value = groupIntervals.get(group.id) ?? group.interval;
    interval.disabled = preview;
    interval.onchange = () => {
      if (interval.value === group.interval) groupIntervals.delete(group.id);
      else groupIntervals.set(group.id, interval.value);
      updateActions();
    };
    properties.append(label, interval);
  } else if (group.interval) properties.append(element("p", "Interval · " + group.interval));
  if (!group.canEditOrder) {
    const order = {Formula:"Determined by formula", OriginalOrder:"Original order"}[group.order] ?? group.order;
    properties.append(element("p", "Group order (read-only): " + order));
  } else {
    const panel = element("fieldset", undefined, "group-order");
    panel.append(element("legend", "Group order"));
    panel.disabled = preview;
    const order = groupOrders.get(group.id) ?? group.order;
    for (const choice of ["Ascending", "Descending"]) {
      const input = element("input");
      input.type = "radio"; input.name = "group-order"; input.checked = order === choice;
      input.onchange = () => {
        if (choice === group.order) groupOrders.delete(group.id);
        else groupOrders.set(group.id, choice);
        updateActions();
      };
      const label = element("label");
      label.append(input, document.createTextNode(choice));
      panel.append(label);
    }
    properties.append(panel);
  }
  if (group.canAddSummary && editorHost?.insertSummary && !preview) addGroupSummary(properties, group);
  const header = group.headerSection >= 0 ? layout.sections[group.headerSection] : undefined;
  for (const rule of header?.formatRules ?? []) addFormatRuleInspector(rule, properties, group);
}

function showSection(properties, section) {
  properties.append(element("h3", section.name));
  for (const rule of section.formatRules ?? []) addFormatRuleInspector(rule, properties, section);
}

function addFormatButton(panel, obj, textElement) {
  const format = element("button",formatCaption(obj));
  format.type = "button"; format.id = "open-object-format";
  format.onclick = () => openFormat(obj, format); panel.append(format);
  if (obj.textElements?.length) {
    const group = element("div", undefined, "text-element-tools");
    const label = element("label", "Text element ");
    const picker = element("select");
    picker.setAttribute("aria-label", "Text element");
    const edit = element("button");
    edit.type = "button";
    for (const run of obj.textElements) {
      const value = run.text.trim() || "(blank text)";
      picker.add(new Option((run.index + 1) + ". " + value, String(run.index)));
    }
    if (obj.textElements.some(run => run.index === textElement)) picker.value = String(textElement);
    const current = () => obj.textElements[picker.selectedIndex];
    picker.onchange = () => { edit.textContent = current().isField ? "Format Embedded Field…" : "Text Formatting…"; };
    picker.onchange();
    edit.onclick = () => openFormat(obj, edit, undefined, current());
    label.append(picker); group.append(label, edit); panel.append(group);
  }
}

function select(obj, scrollTo = false, textElement) {
  const properties = byId("properties");
  const sameObject = selected === obj || (obj?.id && obj.id === selected?.id);
  const boundsOpen = sameObject ? properties.querySelector(".measurements")?.open : undefined;
  selected = obj;
  for (const [key, button] of outlineItems) button.setAttribute("aria-current", String(key === obj));
  for (const [key, node] of canvasItems) node.classList.toggle("selected", !preview && key === obj);
  const isGroup = layout.groups?.includes(obj);
  const isSection = !isGroup && layout.sections?.includes(obj);
  byId("object-picker").value = isGroup ? "group:" + obj.id : isSection ? "section:" + obj.id : String(objectList.indexOf(obj));
  if (scrollTo && obj) canvasItems.get(obj)?.scrollIntoView({ block: "nearest", inline: "nearest" });
  properties.replaceChildren();
  captionField = undefined;
  if (isGroup) { showGroup(properties, obj); addFormatButton(properties, obj, textElement); return; }
  if (isSection) { showSection(properties, obj); addFormatButton(properties, obj, textElement); return; }
  if (!obj) {
    properties.append(element("p", layout.legacyArchive ? "The outline lists the control classes declared in this archive." : "This report has no visible objects."));
    return;
  }
  const section = sectionsByObject.get(obj);
  properties.append(element("h3", obj.name || obj.kind), element("p", section ? section + " · " + obj.kind : obj.kind));
  addFormatButton(properties, obj, textElement);
  if (layout.legacyArchive) return;
  if (obj.editable) {
    const isTitle = obj.kind === "Chart" || obj.kind === "Map";
    const label = element("label", isTitle ? obj.kind + " title" : "Label text"), input = element(obj.canEditParagraphs ? "textarea" : "input");
    label.htmlFor = input.id = "label-text";
    if (input.tagName === "TEXTAREA") input.rows = 2; else input.type = "text";
    input.maxLength = 2048; input.value = currentText(obj);
    const reset = element("button", isTitle ? "Revert title" : "Revert label", "revert");
    reset.type = "button";
    reset.disabled = !labels.has(obj.id);
    const change = () => setCaption(obj, input.value);
    input.oninput = change;
    reset.onclick = () => { input.value = obj.text; change(); input.focus(); };
    captionField = {obj, input, reset};
    properties.append(label, input, reset);
  }
  if (obj.databasePictureIndex != null && !preview) {
    const label = element("label", "Picture field");
    const field = element("select");
    label.htmlFor = field.id = "picture-field";
    for (const choice of layout.reportFields.filter(f => f.kind === "Database picture")) {
      const option = element("option", choice.source);
      option.selected = choice.source.toLowerCase() === obj.binding.toLowerCase();
      field.append(option);
    }
    field.onchange = () => {
      const binding = {scope:byId("scope").value, pictureIndex:obj.databasePictureIndex, source:field.value};
      operation(async () => {
        if (editorHost) await editorHost.setDatabasePictureField(binding);
        else {
          const response = await post("/api/save", file, design(), {}, {setDatabasePictureField:binding});
          const edited = new File([await response.blob()], file.name, {type:file.type});
          setDocument(edited, await read(edited), undefined, binding.scope, {}, undefined, binding.pictureIndex);
        }
      }).finally(() => { if (selected === obj) select(obj); });
    };
    properties.append(label, field);
  }
  else if (obj.binding) properties.append(element("p", obj.binding));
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
  const activeSuppress = suppressFormulas.get(obj.id) ?? obj.suppressFormula;
  let suppressSummary;
  if (activeSuppress) {
    suppressSummary = element("p", "Suppress when" + (obj.suppressSyntax ? " (" + obj.suppressSyntax + ")" : "") + ": " + activeSuppress, "binding-detail");
    suppressSummary.id = "suppress-summary";
    properties.append(suppressSummary);
  }
  if (obj.suppressSyntax && suppressSummary) addSuppressInspector(obj, properties, suppressSummary);
  for (const rule of obj.formatRules ?? []) addFormatRuleInspector(rule, properties, obj);
  if (obj.subreportId) {
    const open = element("button", "Open subreport"); open.onclick = () => editSubreport(obj);
    const links = element("button", "Change subreport links…"); links.onclick = () => openSubreportLinks(obj,links);
    properties.append(open,links);
  }
  if (obj.crossTab) addGridInspector(obj, properties);
  if (obj.font) addFontInspector(obj, properties);
  if (obj.drawingStyle) addDrawingInspector(obj, properties);
  if (obj.canSetDestination && editorHost?.setDrawingDestination && !preview) addDrawingDestination(obj, properties);
  const measures = element("details", undefined, "measurements");
  measures.open = boundsOpen ?? window.innerWidth > 700;
  measures.append(element("summary", "Position and size"));
  const list = element("dl"), inputs = {};
  const bounds = boundsOf(obj);
  for (const [key, label] of [["left", "Left"], ["top", "Top"], ["width", "Width"], ["height", "Height"]]) {
    list.append(element("dt", label));
    const dd = element("dd");
    if (obj.canSetBounds) {
      const input = element("input"); input.type = "number"; input.min = "0"; input.max = key === "left" || key === "top" ? "32767" : "65535";
      input.readOnly = obj.verticalBoundsReadOnly && (key === "top" || key === "height");
      input.value = bounds[key]; input.setAttribute("aria-label", label + " in twips"); inputs[key] = input; dd.append(input);
    } else dd.textContent = bounds[key] + " twips";
    list.append(dd);
  }
  if (obj.canSetBounds) {
    const apply = element("button", "Apply bounds (twips)");
    apply.onclick = () => {
      const values = {};
      const extended = !!editorHost?.extended;
      if (extended && obj.kind === "Line" && (inputs.width.valueAsNumber < 0 || inputs.height.valueAsNumber < 0)) {
        notify("Draw the line from top left to bottom right. Upward diagonals are not supported.", true);
        return;
      }
      for (const [k, input] of Object.entries(inputs)) {
        if (!input.value || !input.checkValidity() || !Number.isInteger(input.valueAsNumber)) { input.reportValidity(); return; }
        values[k] = input.valueAsNumber;
      }
      const refusal = drawingRefusal(obj, values, extended, bounds, drawingStyles.get(obj.id) ?? obj.drawingStyle);
      if (refusal) { notify(refusal, true); return; }
      if (Object.keys(values).every(k => obj.bounds[k] === values[k])) boxes.delete(obj.id); else boxes.set(obj.id, values);
      renderReport(); select(obj); updateActions();
    };
    measures.append(apply);
  }
  measures.append(list); properties.append(measures);
  if (editorHost?.deleteControl && obj.canDelete && !preview) {
    const remove = element("button", "Delete control", "delete-control");
    remove.type = "button";
    remove.onclick = () => operation(() => editorHost.deleteControl(obj.id, byId("scope").value));
    properties.append(remove);
  }
}

if (editorHost) {
  editorHost.start((name, model, edits, selection) =>
    setDocument({name}, model, selection?.id ?? selected?.id, selection?.scope ?? byId("scope").value, edits, selection?.name, selection?.pictureIndex, selection?.textElement));
} else operation(async () => {
  const response = await fetch("/sample.rpt");
  if (!response.ok) throw new Error("The sample is unavailable. Use Open report to choose a file.");
  const sample = new File([await response.blob()], "ReportCustomer.rpt", { type: "application/octet-stream" });
  openWebDocument(sample, await read(sample));
});
