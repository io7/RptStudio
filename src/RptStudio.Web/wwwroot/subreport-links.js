export function showSubreportLinks(layout, selected, readOnly, apply, restoreFocus) {
  const make = (tag, text, className) => {
    const node = document.createElement(tag);
    if (text != null) node.textContent = text;
    if (className) node.className = className;
    return node;
  };
  function labeled(text, input) {
    const label = make("label", text);
    input.setAttribute("aria-label", text);
    label.append(input);
    return label;
  }
  const sources = layout.subreportLinkFields ?? [];
  function tableOf(source) {
    const dot = source.lastIndexOf(".");
    return dot > 0 && !["@","?","#"].includes(source[0]) ? source.slice(0,dot) : "";
  }
  const tables = new Set(sources.map(f => tableOf(f.source)).filter(Boolean));
  function sourceOption(source, value, sourceTables = tables) {
    const table = tableOf(source);
    const label = table ? source.slice(table.length + 1) + (sourceTables.size === 1 && sourceTables.has(table) ? "" : " — " + table) : source;
    const option = new Option(label,value);
    option.title = source;
    return option;
  }
  const placements = layout.sections.flatMap(section => section.objects).filter(o => o.subreportId);
  const groups = placements.map(obj => ({
    obj, fields:layout.subreports.find(child => child.id === obj.subreportId)?.layout.subreportSelectionFields ?? [], rows: [
      ...(obj.subreportLinks ?? []),
      ...(obj.subreportLinkParameters ?? []),
      ...(obj.otherSubreportLinks ?? []).map(link => ({...link, fixed:true}))
    ].map(link => ({link, value:link.source ?? null, filtered:link.selectData === true, field:link.selectionField ?? null}))
  }));
  const dialog = make("dialog", null, "format-dialog subreport-links");
  dialog.setAttribute("aria-labelledby", "links-title");
  const header = make("header"), title = make("h2","Subreport Links");
  title.id = "links-title"; header.append(title);
  const body = make("div", null, "links-body"), placement = make("select"), parameter = make("select");
  groups.forEach(({obj}) => placement.add(new Option(placements.filter(p => p.text === obj.text).length > 1
    ? obj.text + " — " + obj.name : obj.text || obj.name, obj.id)));
  placement.value = selected.id;
  placement.disabled = groups.length < 2;
  const available = make("select"), linked = make("select");
  available.size = linked.size = 7;
  const buttons = make("div", null, "links-actions"), assign = make("button"), remove = make("button","← Remove");
  remove.setAttribute("aria-label","Remove link");
  buttons.append(assign,remove);
  const lists = make("div", null, "links-fields");
  lists.append(labeled("Available fields",available),buttons,labeled("Fields to link to",linked));
  const selection = make("input"); selection.type = "checkbox";
  const filter = make("label", null, "links-filter"), field = make("select");
  filter.append(selection,document.createTextNode("Select data in subreport based on field"));
  const childField = labeled("Subreport field",field);
  body.append(labeled("For subreport",placement),lists,labeled("Subreport parameter field to use",parameter),filter,childField);
  const footer = make("footer"), status = make("output", "", "format-status");
  status.setAttribute("role", "status");
  const cancel = make("button", readOnly ? "Close" : "Cancel"), ok = make("button","OK","primary");
  footer.append(status,cancel);
  if (!readOnly) footer.append(ok);
  const group = () => groups[placement.selectedIndex];
  const current = () => group().rows[parameter.selectedIndex];
  function sharedRows(row) {
    return groups.filter(g => g.obj.subreportId === group().obj.subreportId)
      .flatMap(g => g.rows).filter(r => r.link.parameter === row.link.parameter && r.value);
  }
  function updateFilter(row) {
    const linkedType = sources.find(f => f.source === row?.value)?.parameterType;
    const choices = group().fields.filter(f => f.parameterType === linkedType);
    const childTables = new Set(choices.map(f => tableOf(f.source)).filter(Boolean));
    field.replaceChildren();
    for (const f of choices) field.add(sourceOption(f.source,f.source,childTables));
    if (row?.field && !choices.some(f => f.source === row.field)) field.add(new Option(row.field,row.field));
    field.value = row?.field ?? row?.value ?? "";
    if (field.selectedIndex < 0 && field.options.length) field.selectedIndex = 0;
    filter.hidden = !row?.value || (row.link.selectData == null && !row.link.canSetSelection);
    selection.checked = row?.filtered === true;
    selection.disabled = readOnly || !row?.link.canSetSelection || !choices.length ||
      sharedRows(row).some(r => !r.link.canSetSelection);
    childField.hidden = !selection.checked;
    field.disabled = selection.disabled;
  }
  function changeFilter() {
    const row = current();
    if (!row || selection.disabled) return;
    for (const sibling of sharedRows(row)) {
      sibling.filtered = selection.checked;
      sibling.field = selection.checked ? field.value : null;
    }
    showParameter();
  }
  selection.onchange = field.onchange = changeFilter;
  function updateActions() {
    const row = current();
    const label = row?.value ? "Change link" : "Add link";
    assign.textContent = row?.value ? "Replace →" : "Add →";
    assign.setAttribute("aria-label", label);
    assign.disabled = readOnly || !row || row.link.fixed || !available.value || available.value === row.value;
    remove.disabled = readOnly || !row?.value || !(row.link.canRemove || !row.link.source);
  }
  function showParameter() {
    const row = current();
    available.replaceChildren();
    for (const source of sources) {
      if (row && !row.link.fixed && (row.link.source ? source.type : source.parameterType) !== row.link.type) continue;
      available.add(sourceOption(source.source,source.source));
    }
    if (row?.value) available.value = row.value;
    else available.selectedIndex = -1;
    linked.value = row?.value ? row.link.parameter : "";
    updateFilter(row);
    status.textContent = !group().rows.length ? "This subreport has no linkable parameter fields." :
      row?.link.fixed ? "This stored link is read-only." :
      row?.filtered && sharedRows(row).length > 1 ? "This field filters each placement that uses this subreport parameter." : "";
    updateActions();
  }
  function refresh() {
    linked.replaceChildren();
    for (const row of group().rows) if (row.value) linked.add(sourceOption(row.value,row.link.parameter));
    showParameter();
  }
  function choosePlacement() {
    parameter.replaceChildren();
    for (const row of group().rows) parameter.add(new Option(row.link.parameter,row.link.parameter));
    parameter.disabled = !group().rows.length;
    refresh();
  }
  placement.onchange = choosePlacement;
  parameter.onchange = showParameter;
  available.onchange = updateActions;
  linked.onchange = () => { if (linked.value) { parameter.value = linked.value; showParameter(); } };
  assign.onclick = () => {
    if (assign.disabled) return;
    const row = current();
    if (!row.value) {
      const sibling = sharedRows(row).find(r => r.filtered);
      if (sibling) { row.filtered = true; row.field = sibling.field; }
    }
    row.value = available.value;
    refresh();
  };
  available.ondblclick = assign.onclick;
  remove.onclick = () => { if (!remove.disabled) { current().value = null; refresh(); } };
  cancel.onclick = () => dialog.close();
  let saving = false;
  ok.onclick = async () => {
    if (saving) return;
    const changes = [];
    for (const {obj,rows} of groups) for (const row of rows) {
      const changedFilter = row.value && (row.filtered !== (row.link.selectData === true) || row.field !== (row.link.selectionField ?? null));
      if (!changedFilter && row.value === (row.link.source ?? null)) continue;
      const change = {id:obj.id,parameter:row.link.parameter,source:row.value,action:!row.value ? "Remove" : row.link.source ? "Change" : "Add"};
      if (changedFilter) { change.selectData = row.filtered; change.selectionField = row.field; }
      changes.push(change);
    }
    saving = true; body.inert = footer.inert = true;
    try { if (changes.length) await apply(changes); dialog.close(); }
    catch (error) { status.textContent = error.message; }
    finally { saving = false; body.inert = footer.inert = false; }
  };
  dialog.oncancel = event => { if (saving) event.preventDefault(); };
  dialog.onclose = () => { dialog.remove(); if (document.activeElement === document.body) restoreFocus(); };
  choosePlacement();
  dialog.append(header,body,footer);
  document.body.append(dialog);
  dialog.showModal();
  (available.options.length ? available : cancel).focus();
}
