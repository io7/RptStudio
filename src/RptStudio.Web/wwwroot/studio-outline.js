// Auxiliary outline builders for Field Explorer sections: Database Fields, Running Totals,
// Sort Order and Parameter Fields.
export function createOutlineBuilders({
  state, element, authoring, databaseFieldItems, parameterItems, runningTotalItems, recordSortOrders,
  groupDatabaseFields, openRunningTotal, openRunningTotalFields, openParameterFields, updateActions, setRecordSort
}) {
  const sortKinds = {Group:"Group", Summary:"Summary", Database:"Database field", Formula:"Formula", Record:"Record sort"};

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
    runningTotalItems.clear();
    const layout = state.layout;
    const group = element("details"), heading = element("summary", "Running Total Fields");
    heading.append(element("span", String(layout.runningTotals.length)));
    group.append(heading);
    group.open = true;
    runningTotalItems.set("", heading);
    if (layout.runningTotalOptions) {
      const create = element("button", "New running total…", "running-total-new");
      create.type = "button";
      create.setAttribute("aria-haspopup", "dialog");
      create.disabled = state.preview;
      create.onclick = () => openRunningTotal(create);
      group.append(create);
    }
    if (layout.runningTotalEntries?.length) {
      const manage = element("button", "Edit, rename or delete…", "running-total-new");
      manage.type = "button";
      manage.setAttribute("aria-haspopup", "dialog");
      manage.disabled = state.preview;
      manage.onclick = () => openRunningTotalFields(manage);
      group.append(manage);
    }
    const placeable = new Set(authoring && !state.preview && layout.sections.some(s => s.canInsert)
      ? layout.reportFields.filter(f => f.kind === "Running total").map(f => f.source) : []);
    const editable = new Set((layout.runningTotalEntries ?? []).map(e => e.name));
    for (const {name, field, function:kind} of layout.runningTotals) {
      const source = "#" + name, canPlace = placeable.has(source), canManage = editable.has(name);
      const item = canPlace || canManage ? element("button", source) : element("span", source, "running-total-label");
      const label = layout.runningTotalOptions?.functions.find(f => f.name === kind)?.label ?? kind;
      item.title = source + " · " + label + " · " + field;
      if (canPlace) {
        item.title += " · Select to place in a section";
        item.type = "button";
        item.onclick = () => authoring.selectRunningTotal(source);
      } else if (canManage) {
        item.title += " · Edit, rename or delete";
        item.type = "button";
        item.setAttribute("aria-haspopup", "dialog");
        item.disabled = state.preview;
        item.onclick = () => openRunningTotalFields(item, name);
      }
      runningTotalItems.set(name, item);
      group.append(item);
    }
    return group;
  }

  // The sort keys this scope's design defines, groups first by level, then record sorts in stored order.
  function recordSortOutline(sorts, fields) {
    const {keys = [], unreadable} = sorts ?? {};
    const editable = keys.filter(k => k.canEditDirection && k.id);
    const group = element("details", undefined, "record-sort-outline"), heading = element("summary", "Sort Order");
    heading.append(element("span", String(keys.length)));
    group.append(heading);
    group.open = true;
    const note = element("p", fields ? "Groups come first. Each field breaks ties in the previous fields." :
      "Saved rows may have a different order.", "record-sort-note");
    note.id = "record-sort-note";
    const list = element("ol", undefined, "record-sort-list");
    list.tabIndex = 0;
    list.setAttribute("aria-label", "Sort keys in priority order");
    list.setAttribute("aria-describedby", note.id);
    for (const {id, kind, field, direction, rankedBy, canEditDirection} of keys) {
      const item = element("li");
      const activeDirection = (id && recordSortOrders.get(id)) ?? direction;
      const order = [activeDirection ?? "Unknown direction", sortKinds[kind] ?? kind].join(" · ");
      const orderLine = element("div", order);
      item.append(element("strong", field), orderLine);
      if (canEditDirection && id) {
        const select = element("select", undefined, "record-sort-direction");
        select.setAttribute("aria-label", "Sort direction for " + field);
        select.disabled = state.preview;
        for (const choice of ["Ascending", "Descending"]) select.add(new Option(choice, choice, false, choice === activeDirection));
        select.onchange = () => {
          const choice = select.value;
          if (choice === direction) recordSortOrders.delete(id);
          else recordSortOrders.set(id, choice);
          const updated = [choice, sortKinds[kind] ?? kind].join(" · ");
          orderLine.textContent = updated;
          item.title = [field, updated, rankedBy].filter(Boolean).join(" · ");
          updateActions();
        };
        item.append(select);
        if (fields && !state.preview) {
          const actions = element("div", undefined, "record-sort-actions");
          const index = editable.findIndex(k => k.id === id);
          for (const action of ["Up", "Down", "Remove"]) {
            const button = element("button", action);
            button.type = "button";
            button.setAttribute("aria-label", action === "Remove" ? "Remove sort on " + field :
              "Move " + field + " " + action.toLowerCase());
            button.disabled = (action === "Up" && index === 0) || (action === "Down" && index === editable.length - 1);
            button.onclick = () => setRecordSort({action, field, id});
            actions.append(button);
          }
          item.append(actions);
        }
      }
      if (rankedBy) item.append(element("div", "Ranked by " + rankedBy));
      item.title = [field, order, rankedBy].filter(Boolean).join(" · ");
      list.append(item);
    }
    group.append(note);
    if (keys.length) group.append(list);
    if (fields?.length && !state.preview) {
      const add = element("div", undefined, "record-sort-add");
      const field = element("select");
      field.setAttribute("aria-label", "New sort field");
      for (const name of fields) field.add(new Option(name, name));
      const button = element("button", "Add sort");
      button.type = "button";
      button.onclick = () => setRecordSort({action:"Add", field:field.value});
      add.append(field, button);
      group.append(add);
    }
    if (unreadable) group.append(element("p", `Could not read ${unreadable} stored sort ${unreadable === 1 ? "entry" : "entries"}.`, "record-sort-note"));
    return group;
  }

  // The Field Explorer's Parameter Fields node: each entry opens Parameter Fields with it selected.
  // Like the other authoring commands, it works in Design.
  function parameterOutline(definitions) {
    const layout = state.layout;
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
      item.disabled = state.preview;
      item.onclick = () => openParameterFields(item, name);
      parameterItems.set(name, item);
      group.append(item);
    }
    const create = element("button", "New parameter…", "parameter-new");
    create.type = "button";
    create.setAttribute("aria-haspopup", "dialog");
    create.disabled = state.preview || !layout.canCreateParameter;
    create.title = layout.canCreateParameter ? "Create a parameter field" : layout.parameterReadOnlyReason ?? "";
    create.onclick = () => openParameterFields(create, undefined, true);
    group.append(create);
    return group;
  }

  return {databaseFieldOutline, runningTotalOutline, recordSortOutline, parameterOutline};
}
