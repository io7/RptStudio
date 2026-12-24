// Field Explorer > Parameter Fields for the web editor and the VS Code webview: the list of a report's
// parameter fields with New…, Edit…, Rename… and Delete, and the dialogs of those commands. Each command
// is one SetParameter edit for the report engine, which checks it against the SAP rules. Its message
// shows in the dialog that sent the change, and the dialog stays open.
// New Running Total uses the same dialog shell, focus handling and error display.

const PARAMETER_TYPES = [["String", "String"], ["Number", "Number"], ["Currency", "Currency"], ["Boolean", "Boolean"],
  ["Date", "Date"], ["Time", "Time"], ["DateTime", "Date Time"]];
const PARAMETER_PANEL = [["None", "Do not show"], ["Editable", "Editable"], ["ReadOnly", "Read only"]];
const PARAMETER_FIELDS = ["name", "type", "promptText", "descriptionOnly", "optional", "allowCustomValues", "allowMultipleValues",
  "valueKind", "values", "defaultValue", "minLength", "maxLength", "editMask", "minValue", "maxValue", "showOnPanel"];
let parameterDialogCount = 0;

export function parameterNode(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
}

export function parameterButton(text, action, className) {
  const button = parameterNode("button", text, className);
  button.type = "button";
  if (action) button.onclick = action;
  return button;
}

export function parameterLabel(text, control) {
  const label = parameterNode("label", text);
  label.append(control);
  return label;
}

function parameterCheck(text, checked) {
  const box = parameterNode("input");
  box.type = "checkbox";
  box.checked = !!checked;
  const label = parameterNode("label", undefined, "parameter-check");
  label.append(box, text);
  return {label, box};
}

function parameterTypeName(type) {
  return PARAMETER_TYPES.find(([value]) => value === type)?.[1] ?? type;
}

// A modal dialog in the style of the Format Editor. run(save) keeps the dialog open with the
// engine's message when save fails, and closes it when save succeeds.
export function parameterModal(title, className, restoreFocus) {
  const id = "parameter-dialog-" + ++parameterDialogCount;
  const dialog = parameterNode("dialog", undefined, "format-dialog parameter-modal " + className);
  dialog.setAttribute("aria-labelledby", id);
  const header = parameterNode("header"), heading = parameterNode("h2", title);
  heading.id = id;
  header.append(heading);
  const form = parameterNode("form", undefined, "parameter-form"), body = parameterNode("div", undefined, "parameter-body");
  const status = parameterNode("span", undefined, "parameter-status");
  status.setAttribute("role", "alert");
  const ok = parameterNode("button", "OK", "primary");
  ok.type = "submit";
  const cancel = parameterButton("Cancel", () => dialog.close());
  const footer = parameterNode("footer");
  footer.append(status, ok, cancel);
  form.append(body, footer);
  dialog.append(header, form);
  let saving = false;
  // A message answers the values that were sent. It goes when they change.
  form.addEventListener("input", () => { if (!saving) status.textContent = ""; });
  dialog.oncancel = event => { if (saving) event.preventDefault(); };
  dialog.onclose = () => { dialog.remove(); restoreFocus(); };
  return {
    dialog, header, form, body, status, ok, cancel,
    async run(save, focusOnError) {
      if (saving) return;
      saving = true;
      form.inert = true;
      status.textContent = "";
      let failure;
      try {
        await save();
        dialog.close();
      } catch (error) {
        failure = error.message;
      } finally {
        saving = false;
        form.inert = false;
        if (dialog.open && failure) {
          status.textContent = failure;
          (focusOnError ?? ok).focus();
        }
      }
    },
    open(first) {
      document.body.append(dialog);
      dialog.showModal();
      first?.focus();
    }
  };
}

// Textareas display CR and CRLF as LF. Keep the native spelling until the
// displayed text changes, including when the row moves in the list.
const originalLines = new WeakMap();
function parameterText(value) {
  const input = parameterNode("textarea");
  input.value = value ?? "";
  input.rows = input.value.split("\n", 3).length;
  if (value && input.value !== value) originalLines.set(input, {display: input.value, value});
  return input;
}

function readText(input) {
  const original = originalLines.get(input);
  return original?.display === input.value ? original.value : input.value;
}

// An input for one value of a parameter type, in the invariant text the engine reads:
// 1.5, true, 2024-01-15, 08:30:00 and 2024-01-15T08:30:00.
function parameterValueInput(type, value, label, allowEmpty) {
  let input;
  if (type === "String") {
    input = parameterText(value);
  } else if (type === "Boolean") {
    input = parameterNode("select");
    input.add(new Option(allowEmpty ? "(none)" : "Choose a value", ""));
    input.add(new Option("True", "true"));
    input.add(new Option("False", "false"));
  } else {
    input = parameterNode("input");
    input.type = {Date: "date", Time: "time", DateTime: "datetime-local"}[type] ?? "text";
    if (type === "Time" || type === "DateTime") input.step = 1;
    if (type === "Number" || type === "Currency") input.inputMode = "decimal";
    input.autocomplete = "off";
  }
  if (type !== "String") input.value = value ?? "";
  input.setAttribute("aria-label", label);
  return input;
}

// Browsers drop zero seconds from time inputs. The engine stores seconds, so add them back.
function parameterValueText(type, input) {
  const value = readText(input);
  if (type === "Time" && /^\d\d:\d\d$/.test(value)) return value + ":00";
  if (type === "DateTime" && /T\d\d:\d\d$/.test(value)) return value + ":00";
  return value;
}

function sameParameterDefinition(a, b) {
  const text = definition => JSON.stringify(PARAMETER_FIELDS.map(key => key === "values"
    ? definition.values.map(row => [row.value, row.description ?? null]) : definition[key] ?? null));
  return text(a) === text(b);
}

// The Create New Parameter and Edit Parameter dialog. fillList(kind, request), when the host has one, runs Fetch
// ("sqlite", "sqlserver") or Import ("csv") and resolves with {values, message}, or with nothing when cancelled.
function showParameterDefinition(entry, save, restoreFocus, fillList) {
  const original = entry?.definition;
  const modal = parameterModal(original ? "Edit Parameter" : "Create New Parameter", "parameter-dialog", restoreFocus);
  const name = parameterNode("input");
  name.maxLength = 255;
  name.autocomplete = "off";
  name.spellcheck = false;
  name.value = original?.name ?? "";
  // Rename changes the name, and the references to it, as one command.
  name.readOnly = !!original;
  const type = parameterNode("select");
  for (const [value, label] of PARAMETER_TYPES) type.add(new Option(label, value));
  type.value = original?.type ?? "String";
  const head = parameterNode("div", undefined, "parameter-head");
  head.append(parameterLabel("Name", name), parameterLabel("Type", type));

  const list = parameterNode("fieldset", undefined, "parameter-values");
  list.append(parameterNode("legend", "List of Values"));
  const table = parameterNode("table"), headings = parameterNode("tr"), rows = parameterNode("tbody");
  for (const text of ["Value", "Description", ""]) headings.append(parameterNode("th", text));
  headings.lastElementChild.setAttribute("aria-label", "Row commands");
  const thead = parameterNode("thead");
  thead.append(headings);
  table.append(thead, rows);
  const addValue = parameterButton("Add value", () => {
    addRow("", null);
    rows.lastElementChild.cells[0].firstElementChild.focus();
  });
  // Fetch and Import add rows to the list, or replace it. The engine checks the rows and the host's pickers
  // choose the source. A refused or cancelled attempt leaves the rows as they are.
  const tools = parameterNode("div", undefined, "parameter-commands");
  tools.append(addValue);
  const replace = parameterCheck("Replace the list instead of adding to it", false);
  let filling = false;
  async function fill(kind, button) {
    if (filling) return;
    filling = true;
    modal.form.inert = true;
    modal.status.textContent = kind === "csv" ? "Choose a CSV file…" : "Choose the values…";
    try {
      const kindOfValue = type.value;
      const current = [...rows.rows].map(row => ({value: parameterValueText(kindOfValue, row.cells[0].firstElementChild),
        description: readText(row.cells[1].firstElementChild) || null}));
      let fallback = null;
      if (!defaultValue.disabled && defaultValue.value !== "") fallback = parameterValueText(kindOfValue, defaultValue);
      // Each new value must meet the dialog's limits, as OK checks them.
      const limits = kindOfValue !== "String" && kindOfValue !== "Boolean";
      const bound = input => {
        if (!limits || input.value === "") return null;
        return parameterValueText(kindOfValue, input);
      };
      const request = {type: kindOfValue, current, replace: replace.box.checked, defaultValue: fallback,
        minValue: bound(minValue), maxValue: bound(maxValue), minLength: null, maxLength: null};
      if (kindOfValue === "String") {
        request.minLength = whole(minLength, "minimum length");
        request.maxLength = whole(maxLength, "maximum length");
      }
      const result = await fillList(kind, request);
      if (!modal.dialog.open) return;
      if (!result) { modal.status.textContent = "Nothing was added. The list is unchanged."; return; }
      rows.replaceChildren();
      for (const row of result.values) addRow(row.value, row.description ?? null);
      modal.status.textContent = result.message;
    } catch (error) {
      if (modal.dialog.open) modal.status.textContent = error.message;
    } finally {
      filling = false;
      modal.form.inert = false;
      if (modal.dialog.open) button.focus();
    }
  }
  if (fillList) {
    for (const [text, kind] of [["Fetch from SQLite…", "sqlite"], ["Fetch from SQL Server…", "sqlserver"], ["Import CSV file…", "csv"]]) {
      const button = parameterButton(text, () => fill(kind, button));
      tools.append(button);
    }
  }
  list.append(table, tools);
  if (fillList) list.append(replace.label);

  const options = parameterNode("fieldset", undefined, "parameter-options");
  options.append(parameterNode("legend", "Value Options"));
  const panel = parameterNode("select");
  for (const [value, label] of PARAMETER_PANEL) panel.add(new Option(label, value));
  panel.value = original?.showOnPanel ?? "None";
  const prompt = parameterText(original?.promptText);
  const descriptionOnly = parameterCheck("Prompt With Description Only", original?.descriptionOnly);
  const optional = parameterCheck("Optional Prompt", original?.optional);
  const defaultHost = parameterNode("label", "Default Value", "parameter-wide");
  const notice = entry?.storedDefaultsNotice ? parameterNode("p", entry.storedDefaultsNotice, "parameter-note parameter-wide") : null;
  const custom = parameterCheck("Allow custom values", original?.allowCustomValues ?? true);
  const multiple = parameterCheck("Allow multiple values", original?.allowMultipleValues);
  const discrete = parameterCheck("Allow discrete values", original?.valueKind !== "Range");
  const range = parameterCheck("Allow range values", original?.valueKind === "Range" || original?.valueKind === "DiscreteAndRange");
  const minLength = parameterNode("input"), maxLength = parameterNode("input");
  for (const [input, value] of [[minLength, original?.minLength], [maxLength, original?.maxLength]]) {
    input.type = "number";
    input.min = 0;
    input.step = 1;
    input.value = value ?? "";
  }
  const mask = parameterText(original?.editMask);
  const stringOptions = [parameterLabel("Min Length", minLength), parameterLabel("Max Length", maxLength), parameterLabel("Edit Mask", mask)];
  const minHost = parameterNode("label", "Min Value"), maxHost = parameterNode("label", "Max Value");
  options.append(parameterLabel("Show on (Viewer) Panel", panel), parameterLabel("Prompt Text", prompt), descriptionOnly.label,
    optional.label, defaultHost, custom.label, multiple.label, discrete.label, range.label, ...stringOptions, minHost, maxHost);
  modal.body.append(head, list, options);
  if (notice) defaultHost.after(notice);

  // The typed inputs follow the Type. A value the new type cannot show is cleared.
  let defaultValue, minValue, maxValue;
  function addRow(value, description) {
    const row = parameterNode("tr");
    const valueCell = parameterNode("td"), descriptionCell = parameterNode("td"), commands = parameterNode("td");
    const text = parameterText(description);
    text.setAttribute("aria-label", "Description");
    valueCell.append(parameterValueInput(type.value, value, "Value", false));
    descriptionCell.append(text);
    const up = parameterButton("↑", () => {
      row.previousElementSibling?.before(row);
      labelRows();
      up.focus();
    }, "parameter-row-command");
    const down = parameterButton("↓", () => {
      row.nextElementSibling?.after(row);
      labelRows();
      down.focus();
    }, "parameter-row-command");
    const remove = parameterButton("×", () => {
      const next = row.nextElementSibling ?? row.previousElementSibling;
      row.remove();
      labelRows();
      (next?.cells[0].firstElementChild ?? addValue).focus();
    }, "parameter-row-command");
    commands.append(up, down, remove);
    row.append(valueCell, descriptionCell, commands);
    rows.append(row);
    labelRow(row, rows.rows.length);
  }
  function labelRows() {
    let number = 0;
    for (const row of rows.rows) labelRow(row, ++number);
  }
  function labelRow(row, number) {
    row.cells[0].firstElementChild.setAttribute("aria-label", "Value " + number);
    row.cells[1].firstElementChild.setAttribute("aria-label", "Description " + number);
    const [up, down, remove] = row.cells[2].children;
    up.setAttribute("aria-label", "Move value " + number + " up");
    down.setAttribute("aria-label", "Move value " + number + " down");
    remove.setAttribute("aria-label", "Remove value " + number);
  }
  function typeChanged() {
    const kind = type.value;
    for (const row of rows.rows) {
      const old = row.cells[0].firstElementChild;
      row.cells[0].replaceChildren(parameterValueInput(kind, parameterValueText(kind, old), old.getAttribute("aria-label"), false));
    }
    defaultValue = parameterValueInput(kind, defaultValue ? parameterValueText(kind, defaultValue) : original?.defaultValue, "Default Value", true);
    minValue = parameterValueInput(kind, minValue ? parameterValueText(kind, minValue) : original?.minValue, "Min Value", true);
    maxValue = parameterValueInput(kind, maxValue ? parameterValueText(kind, maxValue) : original?.maxValue, "Max Value", true);
    defaultHost.replaceChildren("Default Value", defaultValue);
    minHost.replaceChildren("Min Value", minValue);
    maxHost.replaceChildren("Max Value", maxValue);
    for (const label of stringOptions) label.hidden = kind !== "String";
    minHost.hidden = maxHost.hidden = kind === "String" || kind === "Boolean";
    range.box.disabled = kind === "Boolean";
    if (kind === "Boolean") { range.box.checked = false; discrete.box.checked = true; }
    kindChanged();
    modal.status.textContent = "";
  }
  // A parameter of range values only has no default value.
  function kindChanged() { defaultValue.disabled = range.box.checked && !discrete.box.checked; }
  for (const row of original?.values ?? []) addRow(row.value, row.description);
  typeChanged();
  type.onchange = typeChanged;
  discrete.box.onchange = range.box.onchange = kindChanged;

  function whole(input, what) {
    if (input.value === "") return null;
    if (!Number.isInteger(input.valueAsNumber)) throw new Error("Enter the " + what + " as a whole number.");
    return input.valueAsNumber;
  }
  function definition() {
    const kind = type.value;
    if (!discrete.box.checked && !range.box.checked) throw new Error("Allow discrete values, range values, or both.");
    let valueKind = "Discrete";
    if (range.box.checked) valueKind = discrete.box.checked ? "DiscreteAndRange" : "Range";
    const values = [];
    for (const row of rows.rows) {
      const value = parameterValueText(kind, row.cells[0].firstElementChild), description = readText(row.cells[1].firstElementChild);
      if (value !== "" || description !== "") values.push({value, description: description === "" ? null : description});
    }
    const optionalText = input => input.value === "" ? null : parameterValueText(kind, input);
    const limits = kind !== "String" && kind !== "Boolean";
    return {
      name: name.value, type: kind, promptText: readText(prompt), descriptionOnly: descriptionOnly.box.checked,
      optional: optional.box.checked, allowCustomValues: custom.box.checked, allowMultipleValues: multiple.box.checked,
      valueKind, values, defaultValue: defaultValue.disabled ? null : optionalText(defaultValue),
      minLength: kind === "String" ? whole(minLength, "minimum length") : null,
      maxLength: kind === "String" ? whole(maxLength, "maximum length") : null,
      editMask: kind === "String" ? readText(mask) : "",
      minValue: limits ? optionalText(minValue) : null, maxValue: limits ? optionalText(maxValue) : null,
      showOnPanel: panel.value
    };
  }
  modal.form.onsubmit = event => {
    event.preventDefault();
    let value;
    try { value = definition(); }
    catch (error) { modal.status.textContent = error.message; return; }
    if (original && sameParameterDefinition(value, original)) { modal.dialog.close(); return; }
    const change = original ? {action: "Edit", name: original.name, definition: value} : {action: "Create", definition: value};
    modal.run(() => save(change), original ? type : name);
  };
  modal.open(original ? type : name);
}

function showParameterRename(entry, save, restoreFocus) {
  const oldName = entry.definition.name;
  const modal = parameterModal("Rename Parameter Field", "parameter-rename", restoreFocus);
  const input = parameterNode("input");
  input.maxLength = 255;
  input.autocomplete = "off";
  input.spellcheck = false;
  input.value = oldName;
  modal.body.append(parameterLabel("Name", input));
  if (entry.uses?.length) modal.body.append(parameterNode("p", "The formulas, selection formulas and placed fields that use the parameter keep using it under the new name.", "parameter-note"));
  modal.form.onsubmit = event => {
    event.preventDefault();
    if (input.value === oldName) { modal.dialog.close(); return; }
    modal.run(() => save({action: "Rename", name: oldName, newName: input.value}), input);
  };
  modal.open(input);
  input.select();
}

function showParameterDelete(entry, save, restoreFocus) {
  const name = entry.definition.name, placed = entry.placedCount ?? 0;
  const modal = parameterModal("Delete Parameter Field", "parameter-confirm", restoreFocus);
  modal.body.append(parameterNode("p", "Delete the parameter field " + name + "?", "parameter-note"));
  if (placed) modal.body.append(parameterNode("p", placed === 1 ? "Its field on the report is deleted with it."
    : "Its " + placed + " fields on the report are deleted with it.", "parameter-note"));
  modal.ok.textContent = "Delete";
  modal.form.onsubmit = event => {
    event.preventDefault();
    modal.run(() => save({action: "Delete", name}));
  };
  modal.open(modal.ok);
}

function describeParameter(entry) {
  const d = entry.definition, lines = [];
  if (entry.canEdit) {
    let line = parameterTypeName(d.type) + ({Range: " · Range values", DiscreteAndRange: " · Discrete and range values"}[d.valueKind] ?? "");
    if (d.allowMultipleValues) line += " · Multiple values";
    lines.push(line);
    if (d.promptText) lines.push("Prompt: " + d.promptText);
  }
  lines.push(entry.uses?.length ? "Used by: " + entry.uses.join(", ") + "." : "Not used in the report.");
  if (entry.readOnlyReason) lines.push(entry.readOnlyReason);
  else if (entry.restriction) lines.push(entry.restriction);
  return lines.join("\n");
}

// The report engine supplies the supported operations and validates the final definition.
// Use the same field dialog as Parameter Fields so errors stay beside the values entered.
export function showNewRunningTotal({options, groups, save, restoreFocus, canPlace}) {
  return showRunningTotalDialog({options, groups, entry: null, save, restoreFocus, canPlace});
}

function showRunningTotalDialog({options, groups, entry, save, restoreFocus, canPlace}) {
  const editing = !!entry;
  const modal = parameterModal(editing ? "Edit Running Total" : "Create Running Total", "running-total-dialog", restoreFocus);
  modal.ok.textContent = editing ? "Save" : "Create";
  const name = parameterNode("input");
  name.required = true;
  name.maxLength = 255;
  name.autocomplete = "off";
  if (editing) { name.value = entry.name; name.readOnly = true; }
  const field = parameterNode("select"), operation = parameterNode("select"), second = parameterNode("select");
  for (const source of options.sources) {
    field.add(new Option(source.source, source.source));
    if (source.numeric) second.add(new Option(source.source, source.source));
  }
  field.value = editing ? entry.field : (options.sources.find(s => s.numeric)?.source ?? options.sources[0].source);
  const parameter = parameterNode("input");
  parameter.type = "number";
  parameter.step = "1";
  const extra = parameterNode("label"), caption = parameterNode("span");
  extra.append(caption);

  function condition(label, initial, initialWhen) {
    const select = parameterNode("select"), values = [undefined];
    select.add(new Option(initial));
    let selectedIndex = 0;
    for (const [index, group] of groups.entries()) {
      select.add(new Option("On change of group " + (index + 1) + " · " + group.field));
      if (initialWhen?.group === index + 1) selectedIndex = values.length;
      values.push({group:index + 1});
    }
    // A change of a formula field is not offered.
    for (const {source} of options.sources.filter(s => !s.source.startsWith("@"))) {
      select.add(new Option("On change of " + source));
      if (initialWhen?.field && initialWhen.field.toLowerCase() === source.toLowerCase()) selectedIndex = values.length;
      values.push({field:source});
    }
    // A condition formula returns True for each record that counts or starts the total over.
    const formulaIndex = values.length;
    select.add(new Option("Use a formula"));
    values.push(undefined);
    const text = parameterNode("textarea"), syntax = parameterNode("select");
    text.rows = 3;
    text.spellcheck = false;
    syntax.add(new Option("Crystal syntax", "Crystal"));
    syntax.add(new Option("Basic syntax", "Basic"));
    const box = parameterNode("div", undefined, "running-total-formula");
    box.append(parameterLabel(label + " formula", text), parameterLabel(label + " syntax", syntax));
    if (initialWhen?.formula != null) {
      selectedIndex = formulaIndex;
      text.value = initialWhen.formula;
      syntax.value = initialWhen.syntax === "Basic" ? "Basic" : "Crystal";
    }
    select.selectedIndex = selectedIndex;
    const update = () => {
      box.hidden = text.disabled = syntax.disabled = select.selectedIndex !== formulaIndex;
      text.required = !box.hidden;
    };
    select.addEventListener("change", update);
    update();
    return {select, box,
      read:() => select.selectedIndex === formulaIndex ? {formula:text.value, syntax:syntax.value} : values[select.selectedIndex]};
  }

  const evaluate = condition("Evaluate", "For each record", entry?.evaluate), reset = condition("Reset", "Never", entry?.reset);
  function updateArgument() {
    const kind = options.functions.find(f => f.name === operation.value)?.argument;
    const number = kind === "Percentile" || kind === "Rank";
    extra.hidden = !kind;
    // Keep only the active control in the label. A hidden numeric input would take
    // the accessible name of the second-field picker.
    extra.replaceChildren(caption, number ? parameter : second);
    parameter.hidden = parameter.disabled = !number;
    parameter.required = number;
    second.hidden = second.disabled = number || !kind;
    caption.textContent = {Weight:"Weight field", SecondField:"Second field", Rank:"Rank", Percentile:"Percentile (0–100)"}[kind] ?? "";
    if (number && parameter.dataset.kind !== kind) {
      parameter.dataset.kind = kind;
      const rank = kind === "Rank";
      parameter.min = rank ? "1" : "0";
      parameter.max = rank ? "65535" : "100";
      parameter.value = rank ? "2" : "50";
    }
  }

  function updateOperations() {
    const previous = operation.value;
    const numeric = options.sources[field.selectedIndex]?.numeric ?? false;
    operation.replaceChildren();
    for (const f of options.functions) {
      if (numeric || !f.numericOnly) operation.add(new Option(f.label, f.name, false, f.name === previous));
    }
    updateArgument();
  }

  field.onchange = updateOperations;
  operation.onchange = updateArgument;
  updateOperations();
  if (editing) {
    if ([...operation.options].some(o => o.value === entry.function)) operation.value = entry.function;
    updateArgument();
    if (entry.parameter != null && !parameter.disabled) parameter.value = String(entry.parameter);
    if (entry.secondaryField && !second.disabled) second.value = entry.secondaryField;
  }
  modal.body.append(parameterLabel("Running total name", name), parameterLabel("Field to summarize", field),
    parameterLabel("Type of summary", operation), extra, parameterLabel("Evaluate", evaluate.select), evaluate.box,
    parameterLabel("Reset", reset.select), reset.box);
  if (!editing && canPlace) modal.body.append(parameterNode("p", "After you create the total, click a report section to place it.", "parameter-detail"));
  modal.form.onsubmit = event => {
    event.preventDefault();
    modal.run(() => save({name:name.value.trim(), field:field.value, function:operation.value,
      parameter:parameter.disabled ? undefined : parameter.valueAsNumber,
      secondaryField:second.disabled ? undefined : second.value,
      evaluate:evaluate.read(), reset:reset.read()}), editing ? field : name);
  };
  modal.open(editing ? field : name);
}

function showRunningTotalRename(entry, save, restoreFocus) {
  const oldName = entry.name;
  const modal = parameterModal("Rename Running Total", "parameter-rename", restoreFocus);
  const input = parameterNode("input");
  input.maxLength = 255;
  input.autocomplete = "off";
  input.spellcheck = false;
  input.value = oldName;
  modal.body.append(parameterLabel("Name", input));
  if (entry.uses?.length) modal.body.append(parameterNode("p", "The formulas, formatting formulas and placed fields that use this running total keep using it under the new name.", "parameter-note"));
  modal.form.onsubmit = event => {
    event.preventDefault();
    const next = input.value.trim();
    if (next === oldName) { modal.dialog.close(); return; }
    modal.run(() => save({action: "Rename", name: oldName, newName: next}), input);
  };
  modal.open(input);
  input.select();
}

function showRunningTotalDelete(entry, save, restoreFocus) {
  const name = entry.name, placed = entry.placedCount ?? 0;
  const modal = parameterModal("Delete Running Total", "parameter-confirm", restoreFocus);
  modal.body.append(parameterNode("p", "Delete the running total " + name + "?", "parameter-note"));
  if (placed) modal.body.append(parameterNode("p", placed === 1 ? "Its field on the report is deleted with it."
    : "Its " + placed + " fields on the report are deleted with it.", "parameter-note"));
  modal.ok.textContent = "Delete";
  modal.form.onsubmit = event => {
    event.preventDefault();
    modal.run(() => save({action: "Delete", name}));
  };
  modal.open(modal.ok);
}

function describeRunningTotal(entry, options) {
  const label = options?.functions.find(f => f.name === entry.function)?.label ?? entry.function;
  const lines = [label + " · " + entry.field];
  lines.push(entry.uses?.length ? "Used by: " + entry.uses.join(", ") + "." : "Not used in the report.");
  if (entry.readOnlyReason) lines.push(entry.readOnlyReason);
  if (entry.restriction) lines.push(entry.restriction);
  return lines.join("\n");
}

export function showRunningTotalFields({title, read, save, create, restoreFocus}, selectName) {
  let state, chosen = selectName;
  const modal = parameterModal(title, "parameter-fields", () => restoreFocus(chosen));
  modal.ok.textContent = "Close";
  modal.cancel.remove();
  modal.form.onsubmit = event => { event.preventDefault(); modal.dialog.close(); };
  const list = parameterNode("select", undefined, "parameter-list");
  list.size = 8;
  list.setAttribute("aria-label", "Running total fields");
  const detail = parameterNode("p", undefined, "parameter-detail");
  detail.id = modal.dialog.getAttribute("aria-labelledby") + "-detail";
  detail.setAttribute("aria-live", "polite");
  list.setAttribute("aria-describedby", detail.id);
  const commands = parameterNode("div", undefined, "parameter-commands");
  const entry = () => state.entries[list.selectedIndex];
  const target = () => list.options.length ? list : createButton;
  const reopen = () => target().focus();
  function command(next) {
    const revision = state.revision;
    return change => save(change, revision).then(() => refresh(change.newName ?? change.definition?.name ?? next));
  }
  const createButton = parameterButton("New…", () => {
    const revision = state.revision;
    showRunningTotalDialog({
      options: state.options, groups: state.groups, entry: null,
      save: definition => create(definition, revision).then(() => refresh(definition.name)),
      restoreFocus: reopen, canPlace: false
    });
  });
  const edit = parameterButton("Edit…", () => {
    const selected = entry();
    const run = command();
    showRunningTotalDialog({
      options: state.options, groups: state.groups, entry: selected,
      save: definition => run({action: "Edit", name: selected.name, definition}),
      restoreFocus: reopen, canPlace: false
    });
  });
  const rename = parameterButton("Rename…", () => showRunningTotalRename(entry(), command(), reopen));
  const remove = parameterButton("Delete", () => {
    const index = list.selectedIndex, next = state.entries[index + 1] ?? state.entries[index - 1];
    showRunningTotalDelete(entry(), command(next?.name), reopen);
  });
  commands.append(createButton, edit, rename, remove);
  modal.body.append(list, commands, detail);

  function refresh(name) {
    state = read();
    list.replaceChildren(...state.entries.map(item => {
      const label = state.options?.functions.find(f => f.name === item.function)?.label ?? item.function;
      return new Option("#" + item.name + " · " + label, item.name);
    }));
    const index = state.entries.findIndex(item => item.name === name);
    list.selectedIndex = index >= 0 ? index : Math.min(Math.max(list.selectedIndex, 0), list.options.length - 1);
    update();
  }
  function update() {
    const selected = entry();
    chosen = selected?.name;
    createButton.disabled = !state.options;
    edit.disabled = !selected?.canEdit || !state.options;
    rename.disabled = !selected?.canRename;
    remove.disabled = !selected?.canDelete;
    if (selected) detail.textContent = describeRunningTotal(selected, state.options);
    else detail.textContent = state.options ? "The report has no running total fields." : "Running totals cannot be edited in this scope.";
  }
  list.onchange = update;
  list.ondblclick = () => { if (!edit.disabled) edit.click(); };
  list.onkeydown = event => {
    if (event.key === "Enter" && !edit.disabled) { event.preventDefault(); edit.click(); }
    else if (event.key === "Delete" && !remove.disabled) { event.preventDefault(); remove.click(); }
    else if (event.key === "F2" && !rename.disabled) { event.preventDefault(); rename.click(); }
  };
  refresh(selectName);
  modal.open(target());
  return () => refresh(chosen);
}

// The Parameter Fields list of one report or subreport. read() returns the current
// {revision, definitions, canCreate, reason}; save(change, revision) resolves after the
// report shows the result. restoreFocus(name) gets the parameter that was selected last.
export function showParameterFields({title, read, save, restoreFocus, fillList}, selectName, createNew = false) {
  let state, chosen = selectName;
  const modal = parameterModal(title, "parameter-fields", () => restoreFocus(chosen));
  modal.ok.textContent = "Close";
  modal.cancel.remove();
  modal.form.onsubmit = event => { event.preventDefault(); modal.dialog.close(); };
  const list = parameterNode("select", undefined, "parameter-list");
  list.size = 8;
  list.setAttribute("aria-label", "Parameter fields");
  const detail = parameterNode("p", undefined, "parameter-detail");
  detail.id = modal.dialog.getAttribute("aria-labelledby") + "-detail";
  detail.setAttribute("aria-live", "polite");
  list.setAttribute("aria-describedby", detail.id);
  const commands = parameterNode("div", undefined, "parameter-commands");
  const entry = () => state.definitions[list.selectedIndex];
  const target = () => list.options.length ? list : create;
  const reopen = () => target().focus();
  // A host undo can refresh the list while a nested dialog still shows the old values.
  function command(next) {
    const revision = state.revision;
    return change => save(change, revision).then(() => refresh(change.newName ?? change.definition?.name ?? next));
  }
  const create = parameterButton("New…", () => showParameterDefinition(null, command(), reopen, fillList));
  const edit = parameterButton("Edit…", () => showParameterDefinition(entry(), command(), reopen, fillList));
  const rename = parameterButton("Rename…", () => showParameterRename(entry(), command(), reopen));
  const remove = parameterButton("Delete", () => {
    const index = list.selectedIndex, next = state.definitions[index + 1] ?? state.definitions[index - 1];
    showParameterDelete(entry(), command(next?.definition.name), reopen);
  });
  commands.append(create, edit, rename, remove);
  modal.body.append(list, commands, detail);

  function refresh(name) {
    state = read();
    list.replaceChildren(...state.definitions.map(item => new Option(item.definition.name + (item.canEdit
      ? " · " + parameterTypeName(item.definition.type) : " · read only"), item.definition.name)));
    const index = state.definitions.findIndex(item => item.definition.name === name);
    list.selectedIndex = index >= 0 ? index : Math.min(Math.max(list.selectedIndex, 0), list.options.length - 1);
    update();
  }
  function update() {
    const selected = entry();
    chosen = selected?.definition.name;
    create.disabled = !state.canCreate;
    create.title = state.canCreate ? "" : state.reason ?? "";
    edit.disabled = !selected?.canEdit;
    rename.disabled = !selected?.canRename;
    remove.disabled = !selected?.canDelete;
    if (selected) detail.textContent = describeParameter(selected);
    else detail.textContent = state.canCreate ? "The report has no parameter fields." : state.reason ?? "";
  }
  list.onchange = update;
  list.ondblclick = () => { if (!edit.disabled) edit.click(); };
  list.onkeydown = event => {
    if (event.key === "Enter" && !edit.disabled) { event.preventDefault(); edit.click(); }
    else if (event.key === "Delete" && !remove.disabled) { event.preventDefault(); remove.click(); }
    else if (event.key === "F2" && !rename.disabled) { event.preventDefault(); rename.click(); }
  };
  refresh(selectName);
  modal.open(target());
  if (createNew && !create.disabled) create.click();
  return () => refresh(chosen);
}
