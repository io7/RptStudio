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
  const toRow = link => ({link, value:link.source ?? null, filtered:link.selectData === true, field:link.selectionField ?? null});
  // The blank row becomes "Pm-<source>" when a source is added to it.
  const newRow = canSetSelection => toRow({parameter:"", isNew:true, canSetSelection});
  const groups = placements.map(obj => {
    const fields = layout.subreports.find(child => child.id === obj.subreportId)?.layout.subreportSelectionFields;
    const rows = [
      ...(obj.subreportLinks ?? []),
      ...(obj.subreportLinkParameters ?? []),
      ...(obj.otherSubreportLinks ?? []).map(link => ({...link, fixed:true}))
    ].map(toRow);
    if (!readOnly && obj.canLinkNewParameter && sources.some(f => f.createsParameter)) rows.push(newRow(fields != null));
    return {obj, fields:fields ?? [], rows};
  });
  const parameterName = row => !row.link.isNew ? row.link.parameter : row.value ? row.link.parameter + " (new)" : "New parameter";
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
      .flatMap(g => g.rows).filter(r => r.link.parameter.toLowerCase() === row.link.parameter.toLowerCase() && r.value);
  }
  // An existing Int32 source feeds a Number parameter.
  const parameterType = link => link.source && link.type === 4 ? 6 : link.type;
  function updateFilter(row) {
    // A stored source that no new link can take is not listed, so its link gives the value type.
    const storedType = row?.value && row.value === row.link.source ? parameterType(row.link) : undefined;
    const linkedType = sources.find(f => f.source === row?.value)?.parameterType ?? storedType;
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
      if (row?.link.isNew) { if (!source.createsParameter) continue; }
      else if (row && !row.link.fixed && source.parameterType !== parameterType(row.link)) continue;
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
  function refresh(selectedRow = current()) {
    parameter.replaceChildren();
    linked.replaceChildren();
    for (const row of group().rows) {
      parameter.add(new Option(parameterName(row),row.link.parameter));
      if (row.value) linked.add(sourceOption(row.value,row.link.parameter));
    }
    parameter.selectedIndex = Math.max(0,group().rows.indexOf(selectedRow));
    parameter.disabled = !group().rows.length;
    showParameter();
  }
  function choosePlacement() {
    refresh(group().rows[0]);
  }
  placement.onchange = choosePlacement;
  parameter.onchange = showParameter;
  available.onchange = updateActions;
  linked.onchange = () => { if (linked.value) { parameter.value = linked.value; showParameter(); } };
  // SP40's name for a link parameter is "Pm-" and the source. Its data selection starts on the child's column of the same name.
  function nameNewRow(row, source) {
    const name = "Pm-" + source;
    const existing = group().rows.find(r => r !== row && r.link.parameter.toLowerCase() === name.toLowerCase());
    if (existing) return existing;
    row.link.parameter = name;
    const type = sources.find(f => f.source === source).parameterType;
    const column = value => value.slice(value.lastIndexOf(".") + 1).toLowerCase();
    let matches = group().fields.filter(f => f.parameterType === type && f.source === source);
    if (!matches.length && tableOf(source))
      matches = group().fields.filter(f => f.parameterType === type && column(f.source) === column(source));
    row.filtered = row.link.canSetSelection && matches.length === 1;
    row.field = row.filtered ? matches[0].source : null;
    return row;
  }
  assign.onclick = () => {
    if (assign.disabled) return;
    let row = current();
    if (row.link.isNew) {
      const blank = !row.value, target = nameNewRow(row,available.value);
      const refused = target === row ? "" :
        target.value || target.link.fixed ? "This placement already links " + target.link.parameter + "." :
        target.link.type !== sources.find(f => f.source === available.value).parameterType ?
          "The subreport parameter " + target.link.parameter + " takes another value type." : "";
      if (refused) {
        refresh(target);
        status.textContent = refused;
        return;
      }
      if (target !== row) {
        if (row.value) group().rows.splice(group().rows.indexOf(row),1);
        row = target;
      } else if (blank && group().rows.at(-1) === row) group().rows.push(newRow(row.link.canSetSelection));
    }
    // The placements of one subreport share its data selection. A row that takes a parameter shows what another one has.
    if (!row.value || row.link.isNew) {
      const sibling = sharedRows(row).find(r => r !== row && !r.link.fixed);
      if (sibling) { row.filtered = sibling.filtered; row.field = sibling.field; }
    }
    row.value = available.value;
    refresh(row);
  };
  available.ondblclick = assign.onclick;
  remove.onclick = () => {
    if (remove.disabled) return;
    const row = current();
    row.value = null;
    row.filtered = row.link.selectData === true;
    row.field = row.link.selectionField ?? null;
    if (!row.link.isNew) return refresh(row);
    // A new parameter that loses its link is not created.
    group().rows.splice(group().rows.indexOf(row),1);
    refresh(group().rows.at(-1));
  };
  cancel.onclick = () => dialog.close();
  let saving = false;
  ok.onclick = async () => {
    if (saving) return;
    const changes = [];
    for (const {obj,rows} of groups) for (const row of rows) {
      const changedFilter = row.value && (row.filtered !== (row.link.selectData === true) || row.field !== (row.link.selectionField ?? null));
      if (!changedFilter && row.value === (row.link.source ?? null)) continue;
      const change = {id:obj.id,parameter:row.link.parameter,source:row.value,
        action:!row.value ? "Remove" : row.link.isNew ? "Create" : row.link.source ? "Change" : "Add"};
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
