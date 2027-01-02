// Selected object, group and section inspector panel.
export function createInspector({
  state, byId, element, editorHost,
  bindings, labels, boxes, grids, fonts, drawingStyles, groupOrders, groupIntervals, suppressFormulas, formatFormulas,
  previewSummaries, canvasItems, outlineItems, sectionsByObject, objectList,
  boundsOf, isDiagonal, currentText, formatCaption, drawingRefusal,
  design, post, read, setDocument, operation, renderReport, updateActions, updateSave, notify,
  setCaption, editSubreport, openFormat, openTextObject, reportFonts, openSubreportLinks, openGroupOrder, groupOrderText, groupRank
}) {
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
      const label = element("label", "Preview summaries"), picker = element("select");
      label.htmlFor = picker.id = "grid-preview-summaries";
      const names = obj.crossTab.measures.map(m => m.label);
      names.forEach((name, index) => picker.add(new Option(name, String(index))));
      picker.add(new Option("All summaries", "all"));
      picker.value = previewSummaries.get(obj) ?? "0";
      picker.onchange = () => previewSummaries.set(obj, picker.value);
      const field = element("div", undefined, "grid-preview-choice");
      field.append(label, picker); panel.append(field);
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
      if (input.size > 1024 * 1024) throw new Error("Choose a JSON file of 1 MiB or less.");
      const data = await (await post("/api/preview-grid", state.file, design(), {id:obj.id,data:input,measure:choice()})).json();
      showGrid(data);
    });
    function showGrid(data) {
      if (!data || state.selected !== obj) return;
      const dialog = element("dialog"), table = element("table"), header = element("tr");
      data.headers.forEach(h => header.append(element("th",h))); table.append(header);
      data.rows.forEach(r => { const tr=element("tr"); r.forEach(v=>tr.append(element("td",v))); table.append(tr); });
      const close = element("button","Close"); close.onclick = () => dialog.close();
      dialog.append(element("h2","Cross-tab preview"),table,close); document.body.append(dialog);
      dialog.onclose = () => dialog.remove(); dialog.showModal();
    }
    properties.append(panel, choose, button);
  }

  // A check belongs to one draft in one open inspector. Reopening the same
  // object or typing the same text again still creates a different draft.
  function bindFormulaEditor({owner, input, apply, reset, error, check, store}) {
    let revision = 0;
    function checking(value) {
      apply.disabled = value;
      apply.setAttribute("aria-busy", String(value));
      updateSave();
    }
    function invalidate() {
      revision++;
      checking(false);
      error.textContent = "";
    }
    input.oninput = invalidate;
    apply.onclick = async () => {
      const request = ++revision;
      const current = () => request === revision && input.isConnected && state.selected === owner;
      checking(true);
      error.textContent = "";
      try {
        const normalized = await check(input.value);
        if (current()) store(normalized);
      } catch (e) {
        if (current()) error.textContent = e.message;
      } finally {
        if (current()) checking(false);
      }
    };
    reset.onclick = () => {
      invalidate();
      store();
      input.focus();
    };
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
    bindFormulaEditor({
      owner: obj, input, apply, reset, error,
      check: async formula => editorHost ? editorHost.checkSuppress(obj.id, formula)
        : (await post("/api/check-suppress", state.file, null, {id:obj.id, formula})).json(),
      store(normalized = obj.suppressFormula) {
        if (normalized === obj.suppressFormula) suppressFormulas.delete(obj.id);
        else suppressFormulas.set(obj.id, normalized);
        input.value = active();
        summary.textContent = "Suppress when (" + obj.suppressSyntax + "): " + active();
        reset.disabled = !suppressFormulas.has(obj.id);
        updateActions();
      }
    });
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
    bindFormulaEditor({
      owner, input, apply, reset, error,
      check: async formula => editorHost ? editorHost.checkFormat(rule.id, formula)
        : (await post("/api/check-format", state.file, null, {id:rule.id, formula})).json(),
      store(normalized = rule.formula) {
        if (normalized === rule.formula) formatFormulas.delete(rule.id);
        else formatFormulas.set(rule.id, normalized);
        input.value = active();
        summary.textContent = rule.label + " (" + rule.syntax + "): " + active();
        reset.disabled = !formatFormulas.has(rule.id);
        updateActions();
      }
    });
    panel.append(summary, label, input, apply, reset, error);
    properties.append(panel);
  }

  function addDrawingDestination(obj, properties) {
    const layout = state.layout;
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
    const families = new Set([...reportFonts(state.layout), font.family]);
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
    const layout = state.layout;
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
    const argumentLabel = element("label"), argumentCaption = document.createTextNode(""), argument = element("input");
    argument.type = "number";
    argument.step = "1";
    argument.required = true;
    argumentLabel.append(argumentCaption, argument);
    const weightLabel = element("label", "Weight field"), weight = element("select");
    for (const source of sources.filter(s => s.numeric && !s.rankedOnly)) weight.append(new Option(source.source, source.source));
    weightLabel.append(weight);
    // A percentage divides by the total for the whole report or for a group outside this one.
    const showLabel = element("label", "Show as"), show = element("select");
    show.append(new Option("Value", ""), new Option("Percentage of the report total", "Report"));
    for (const outer of layout.groups.filter(g => g.level < group.level))
      show.append(new Option("Percentage of the total for each " + outer.label, outer.id));
    showLabel.append(show);
    const selected = () => layout.summaryFunctions[functionSelect.selectedIndex];
    const percentage = () => !showLabel.hidden && show.value;
    const refreshFields = () => {
      const previous = field.value;
      field.replaceChildren();
      const fn = selected();
      for (const source of sources.filter(s => s.rankedOnly ? fn.ranked : s.numeric || !fn.numericOnly || fn.textAndDates && s.textOrDate))
        field.append(new Option(source.source, source.source));
      if (Array.from(field.options).some(o => o.value === previous)) field.value = previous;
      weightLabel.hidden = weight.disabled = fn.argument !== "Weight";
      const kind = weight.disabled ? fn.argument : null;
      argumentLabel.hidden = argument.disabled = !kind;
      showLabel.hidden = show.disabled = !fn.canBePercentage || !group.canAddSummary;
      if (reportTotal) reportTotal.disabled = Boolean(percentage());
      argumentCaption.textContent = kind === "Rank" ? "Rank" : "Percentile (0–100)";
      if (kind && argument.dataset.kind !== kind) {
        argument.dataset.kind = kind;
        argument.min = kind === "Rank" ? "1" : "0";
        argument.max = kind === "Rank" ? "65535" : "100";
        argument.value = kind === "Rank" ? "2" : "50";
      }
    };
    functionSelect.onchange = show.onchange = refreshFields;
    operationLabel.append(functionSelect);
    fieldLabel.append(field);
    const addButton = (text, wholeReport) => {
      const button = element("button", text);
      button.type = "button";
      button.onclick = () => {
        const fn = selected();
        if (!argument.disabled && !argument.reportValidity()) return;
        const summary = {groupId:group.id, field:field.value, function:fn.name};
        if (!argument.disabled) summary.parameter = Number(argument.value);
        if (!weight.disabled) summary.secondaryField = weight.value;
        if (wholeReport) summary.wholeReport = true;
        else if (percentage()) summary.percentageOf = percentage();
        operation(() => editorHost.insertSummary(summary));
      };
      return button;
    };
    panel.append(operationLabel, fieldLabel, argumentLabel, weightLabel, showLabel);
    if (group.canAddSummary) panel.append(addButton("Add summary", false));
    const reportTotal = layout.canSummarizeReport ? addButton("Add report total", true) : null;
    if (reportTotal) panel.append(reportTotal);
    refreshFields();
    properties.append(panel);
  }

  function showGroup(properties, group) {
    const layout = state.layout;
    properties.append(element("h3", "Group by " + group.field));
    if (group.canEditInterval) {
      // A Time field has no calendar intervals to choose from.
      const label = element("label", group.intervals.includes("Daily") ? "Calendar interval" : "Time interval"), interval = element("select");
      interval.id = "group-calendar-interval";
      label.htmlFor = interval.id;
      for (const name of group.intervals) interval.append(new Option(name, name));
      interval.value = groupIntervals.get(group.id) ?? group.interval;
      interval.disabled = state.preview;
      interval.onchange = () => {
        if (interval.value === group.interval) groupIntervals.delete(group.id);
        else groupIntervals.set(group.id, interval.value);
        updateActions();
      };
      properties.append(label, interval);
    } else if (group.interval) properties.append(element("p", "Interval · " + group.interval));
    const canChange = group.canSetOrder || !!groupRank(group);
    if (!group.canEditOrder) {
      properties.append(element("p", (canChange ? "Group order: " : "Group order (read-only): ") + groupOrderText(group)));
      for (const named of group.order === "Specified" ? group.orderDetails?.named ?? [] : [])
        properties.append(element("p", named.name, "group-order-name"));
    } else {
      const panel = element("fieldset", undefined, "group-order");
      panel.append(element("legend", "Group order"));
      panel.disabled = state.preview;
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
    if (canChange) {
      const change = element("button", group.canSetOrder ? "Specified order or formula…" : "Change Top N or Bottom N…");
      change.type = "button";
      change.id = "group-order-change";
      change.disabled = state.preview;
      change.onclick = () => openGroupOrder(group);
      properties.append(change);
    }
    // The engine names the sum only for a plain group that it can rank.
    if (group.rankField && !groupRank(group)) {
      const create = element("button", "Rank groups…");
      create.type = "button";
      create.id = "group-rank-create";
      create.disabled = state.preview;
      create.onclick = () => openGroupOrder(group, true);
      properties.append(create);
    }
    if ((group.canAddSummary || layout.canSummarizeReport && layout.summaryFunctions.length) && editorHost?.insertSummary && !state.preview)
      addGroupSummary(properties, group);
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
    if (obj.canFormatText && !state.preview) {
      const edit = element("button", obj.editable ? "Edit Formatted Text…" : "Edit Text Object…");
      edit.type = "button"; edit.id = "open-text-object";
      edit.onclick = () => openTextObject(obj, edit); panel.append(edit);
    }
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
    const layout = state.layout;
    const properties = byId("properties");
    const sameObject = state.selected === obj || (obj?.id && obj.id === state.selected?.id);
    const boundsOpen = sameObject ? properties.querySelector(".measurements")?.open : undefined;
    state.selected = obj;
    for (const [key, button] of outlineItems) button.setAttribute("aria-current", String(key === obj));
    for (const [key, node] of canvasItems) node.classList.toggle("selected", !state.preview && key === obj);
    const isGroup = layout.groups?.includes(obj);
    const isSection = !isGroup && layout.sections?.includes(obj);
    byId("object-picker").value = isGroup ? "group:" + obj.id : isSection ? "section:" + obj.id : String(objectList.indexOf(obj));
    if (scrollTo && obj) canvasItems.get(obj)?.scrollIntoView({ block: "nearest", inline: "nearest" });
    properties.replaceChildren();
    updateSave();
    state.captionField = undefined;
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
      state.captionField = {obj, input, reset};
      properties.append(label, input, reset);
    }
    if (obj.databasePictureIndex != null && !state.preview) {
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
            const response = await post("/api/save", state.file, design(), {}, {setDatabasePictureField:binding});
            const edited = new File([await response.blob()], state.file.name, {type:state.file.type});
            setDocument(edited, await read(edited), undefined, binding.scope, {}, undefined, binding.pictureIndex);
          }
        }).finally(() => { if (state.selected === obj) select(obj); });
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
    if (obj.canSetDestination && editorHost?.setDrawingDestination && !state.preview) addDrawingDestination(obj, properties);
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
    if (editorHost?.deleteControl && obj.canDelete && !state.preview) {
      const remove = element("button", "Delete control", "delete-control");
      remove.type = "button";
      remove.onclick = () => operation(() => editorHost.deleteControl(obj.id, byId("scope").value));
      properties.append(remove);
    }
  }

  return {select};
}
