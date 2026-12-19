// Formula Workshop modal dialog: browse, draft, check and save report formulas and custom functions.
export function createFormulaWorkshop({
  state, byId, editorHost, docs, design, post, read, setDocument, select, notify,
  outlineItems, canvasItems, objectList, createFormulaComponents
}) {
  function openWorkshop(placement, opener) {
    if (state.busy || placement && (state.preview || placement !== state.selected)) return;
    const dialog = byId("script-dialog"), list = byId("script-list"), form = byId("script-form");
    const name = byId("script-name"), syntax = byId("script-syntax"), type = byId("script-type"), source = byId("script-text");
    const nulls = byId("script-nulls");
    const status = byId("script-status"), scope = byId("scope").value;
    let revision = docs.get("").revision;
    const scripts = new Map((state.layout.scripts ?? []).map(s => [String(s.ordinal), s]));
    const initial = placement && String(placement.formulaOrdinal);
    if (placement && scripts.get(initial)?.kind !== "Formula field") return;
    const fromOutline = placement && opener === outlineItems.get(placement);
    const drafts = new Map();
    const draftKey = id => scripts.get(id)?.draftKey ?? id;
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
      // Adding a field renumbers later scripts, including the selection
      // formulas. Repeated formatting names keep their order within the scope.
      const occurrences = new Map();
      for (const script of report.scripts ?? []) {
        const id = String(script.ordinal);
        const key = JSON.stringify([script.kind, script.name]);
        const occurrence = occurrences.get(key) ?? 0;
        occurrences.set(key, occurrence + 1);
        scripts.set(id, {...script, draftKey:key + occurrence});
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
      if (active != null) drafts.set(draftKey(active), values());
      active = list.value;
      const script = scripts.get(active), draft = drafts.get(draftKey(active)) ?? script;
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
      else script.name = script.name.trim();
      if (active === "function") script.kind = "Custom function";
      submitting = true;
      form.inert = true;
      status.textContent = "";
      try {
        if (docs.get("").revision !== revision) throw new Error("The report changed. Reopen the workshop before applying this draft.");
        if (action === "check") {
          status.textContent = editorHost ? await editorHost.checkScript(script)
            : await (await post("/api/check-script", state.file, null, {script:JSON.stringify(script)})).json();
        } else {
          const stored = scripts.get(active);
          const unchanged = stored && stored.name === script.name && stored.syntax === script.syntax && stored.resultType === script.resultType
            && (stored.defaultValuesForNulls ?? undefined) === script.defaultValuesForNulls && stored.text.replace(/\r\n?/g, "\n") === script.text;
          if (!unchanged) {
            if (editorHost) await editorHost.setScript(script);
            else {
              const response = await post("/api/save", state.file, design(), {}, {setScript:script});
              const edited = new File([await response.blob()], state.file.name, {type:state.file.type});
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
            drafts.delete(draftKey(active));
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
  return openWorkshop;
}
