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
  function sourceOption(source, value) {
    const table = tableOf(source);
    const label = table ? source.slice(table.length + 1) + (tables.size === 1 && tables.has(table) ? "" : " — " + table) : source;
    const option = new Option(label,value);
    option.title = source;
    return option;
  }
  const placements = layout.sections.flatMap(section => section.objects).filter(o => o.subreportId);
  const groups = placements.map(obj => ({
    obj, rows: [
      ...(obj.subreportLinks ?? []),
      ...(obj.subreportLinkParameters ?? []),
      ...(obj.otherSubreportLinks ?? []).map(link => ({...link, fixed:true}))
    ].map(link => ({link, value:link.source ?? null}))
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
  const selection = make("input"); selection.type = "checkbox"; selection.disabled = true;
  const filter = make("label", null, "links-filter"), field = make("span");
  filter.append(selection,document.createTextNode("Select data in subreport based on field"),field);
  body.append(labeled("For subreport",placement),lists,labeled("Subreport parameter field to use",parameter),filter);
  const footer = make("footer"), status = make("output", "", "format-status");
  status.setAttribute("role", "status");
  const cancel = make("button", readOnly ? "Close" : "Cancel"), ok = make("button","OK","primary");
  footer.append(status,cancel);
  if (!readOnly) footer.append(ok);
  const group = () => groups[placement.selectedIndex];
  const current = () => group().rows[parameter.selectedIndex];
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
    filter.hidden = !row?.value || row.link.selectData == null;
    selection.checked = row?.link.selectData === true;
    field.textContent = selection.checked ? (row.link.selectionField ?? "") : "";
    status.textContent = !group().rows.length ? "This subreport has no linkable parameter fields." :
      row?.link.fixed ? "This stored link is read-only." : "";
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
  assign.onclick = () => { if (!assign.disabled) { current().value = available.value; refresh(); } };
  available.ondblclick = assign.onclick;
  remove.onclick = () => { if (!remove.disabled) { current().value = null; refresh(); } };
  cancel.onclick = () => dialog.close();
  let saving = false;
  ok.onclick = async () => {
    if (saving) return;
    const changes = groups.flatMap(({obj,rows}) => rows.filter(row => row.value !== (row.link.source ?? null)).map(row =>
      ({id:obj.id,parameter:row.link.parameter,source:row.value,action:!row.value ? "Remove" : row.link.source ? "Change" : "Add"})));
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
