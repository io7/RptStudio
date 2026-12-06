import {createFormulaComponents} from "./formula-components.js";

// Object Properties shares one draft across all tabs. A nested formula dialog edits that draft.
export function showFormatEditor(model, check, apply, restoreFocus, readOnly = false, initialSection, expertTitle, vocabulary, references) {
  const node = (tag, text, cls) => {
    const item = document.createElement(tag);
    if (cls) item.className = cls;
    if (text != null) item.textContent = text;
    return item;
  };
  const button = (text, action, cls) => {
    const b = node("button", text, cls);
    b.type = "button"; b.onclick = action; return b;
  };
  // The browser dispatches close after focus can already have moved to a new menu
  // or dialog. Leave an explicit navigation intact while restoring the usual opener.
  function returnFocus(closed, previous, restore) {
    const focused = document.activeElement;
    closed.remove();
    if (focused === previous || focused === document.body || !focused?.isConnected) restore();
  }
  const previous = document.activeElement;
  const dialog = node("dialog", null, "format-dialog");
  dialog.setAttribute("aria-labelledby", "format-title");
  const sections = model.sections;
  const heading = node("h2", sections ? "Section Expert" : expertTitle ?? "Format Editor");
  heading.id = "format-title";
  const header = node("header");
  header.append(heading);
  if (!sections) header.append(node("span", model.name, "format-object"));
  const notice = node("output", null, "format-status");
  notice.setAttribute("aria-live", "polite");
  let working = false;
  function makePage(properties, section) {
    const tabs = node("div", null, "format-tabs");
    tabs.setAttribute("role", "tablist"); tabs.setAttribute("aria-label", expertTitle ? expertTitle.replace(" Expert", " properties") : "Format properties");
    const panels = node("div", null, "format-panels");
    const edits = new Map();
    function update(prop, fields) {
      const entry = {...edits.get(prop.key), key:prop.key, ...fields};
      if (entry.value === prop.value || (prop.mixed && entry.value === "")) delete entry.value;
      if (entry.formula != null) {
        if (!entry.formula) { delete entry.syntax; delete entry.defaultValuesForNulls; }
        const original = (prop.formula ?? "").replace(/\r\n?/g,"\n");
        if (entry.formula === original && (!entry.formula || entry.syntax === (prop.syntax ?? "Crystal") &&
            entry.defaultValuesForNulls === prop.defaultValuesForNulls)) {
          delete entry.formula; delete entry.syntax; delete entry.defaultValuesForNulls;
        }
      }
      if (Object.keys(entry).length > 1) edits.set(prop.key,entry); else edits.delete(prop.key);
      notice.textContent = "";
    }
    function formula(prop, owner) {
      const child = node("dialog", null, "format-dialog formula-dialog");
      child.setAttribute("aria-labelledby","format-formula-title");
      const title = node("h2", prop.label + " formula"); title.id = "format-formula-title";
      const titlebar = node("header"); titlebar.append(title);
      const body = node("div", null, "formula-body");
      const lang = node("select"), label = node("label","Syntax"), source = node("textarea");
      for (const value of ["Crystal","Basic"]) lang.append(node("option",value));
      lang.setAttribute("aria-label","Syntax");
      label.append(lang);
      const edit = edits.get(prop.key), settings = node("div",null,"formula-settings");
      settings.append(label);
      const nulls = node("select");
      if (typeof prop.defaultValuesForNulls === "boolean") {
        nulls.setAttribute("aria-label","Null treatment");
        nulls.append(new Option("Exceptions for Nulls","exception"),new Option("Default Values for Nulls","default"));
        nulls.value = (edit?.defaultValuesForNulls ?? prop.defaultValuesForNulls) ? "default" : "exception";
        const nullLabel = node("label","Null treatment"); nullLabel.append(nulls); settings.append(nullLabel);
      }
      lang.value = edit?.syntax ?? prop.syntax ?? "Crystal";
      source.value = edit?.formula ?? prop.formula ?? "";
      source.rows = 8; source.maxLength = 65534; source.spellcheck = false;
      source.setAttribute("aria-label",prop.label + " formula");
      const hint = prop.key === "SectionSuppress" ? "Return True to hide this section." : prop.key === "Suppress" ? "Return True to hide this object." : "Return " + prop.resultType + (prop.key === "FontSize" ? " in points." : ".");
      const components = createFormulaComponents(source, vocabulary, references);
      const refresh = () => components.update(lang.value, "Formatting");
      refresh(); lang.onchange = refresh;
      body.append(settings,node("p",hint,"format-hint"),components.panel,source);
      const message = node("output",null,"format-status"); message.setAttribute("aria-live","polite");
      body.oninput = () => { message.textContent = ""; };
      const footer = node("footer"); footer.append(message);
      let checking = false;
      async function submit(save) {
        if (checking) return;
        checking = true; footer.inert = body.inert = true;
        try {
          const draft = {key:prop.key,formula:source.value,syntax:lang.value};
          if (typeof prop.defaultValuesForNulls === "boolean") draft.defaultValuesForNulls = nulls.value === "default";
          if (draft.formula.trim()) await check(draft,section);
          if (save) { update(prop,draft); mark(owner,prop); child.close(); }
          else message.textContent = draft.formula.trim() ? "Formula checked." : "No formula.";
        } catch (error) { message.textContent = error.message; }
        finally { checking = false; footer.inert = body.inert = false; }
      }
      footer.append(button("Check",()=>submit(false)), button("Cancel",()=>child.close()),button("OK",()=>submit(true),"primary"));
      const remove = button("Remove formula",()=>{ update(prop,{formula:"",syntax:lang.value}); mark(owner,prop); child.close(); });
      if (edit?.formula || prop.formula) body.append(remove);
      child.oncancel = e => { if (checking) e.preventDefault(); };
      const previousFormulaFocus = document.activeElement;
      child.onclose = () => returnFocus(child, previousFormulaFocus, () => owner.focus());
      child.append(titlebar,body,footer); document.body.append(child); child.showModal(); source.focus();
    }
    function mark(b,p) {
      const exists = Boolean((edits.get(p.key)?.formula ?? p.formula)?.trim());
      b.classList.toggle("has-formula",exists);
      b.setAttribute("aria-label",(exists ? "Edit " : "Add ") + p.label + " formula");
      b.title = b.getAttribute("aria-label");
    }
    const pages = new Map();
    const order = new Set(properties.map(p => p.tab));
    function activate(name, focus) {
      if (!pages.has(name)) name = pages.keys().next().value;
      for (const [tab,entry] of pages) {
        const active = tab === name;
        entry.panel.hidden = !active; entry.tab.tabIndex = active ? 0 : -1;
        entry.tab.setAttribute("aria-selected",String(active));
        if (active && focus) entry.tab.focus();
      }
    }
    for (const name of order) {
      const list = properties.filter(p => p.tab === name);
      if (!list.length) continue;
      const tab = button(name,()=>activate(name,true));
      tab.id = "format-tab-" + pages.size; tab.setAttribute("role","tab");
      const panel = node("div",null,"format-page"); panel.id = "format-page-" + pages.size;
      panel.setAttribute("role","tabpanel"); panel.setAttribute("aria-labelledby",tab.id);
      tab.setAttribute("aria-controls",panel.id); pages.set(name,{tab,panel}); tabs.append(tab); panels.append(panel);
      tab.onkeydown = e => {
        const names = [...pages.keys()], i = names.indexOf(name);
        const next = {ArrowLeft:(i+names.length-1)%names.length,ArrowRight:(i+1)%names.length,Home:0,End:names.length-1}[e.key];
        if (next != null) { e.preventDefault(); activate(names[next],true); }
      };
      for (const p of list) {
        const row = node("div",null,"format-row"), label = node("label",p.label), id = "format-value-" + p.key;
        row.append(label);
        if (readOnly || p.input === "readonly") {
          const value = p.choices?.find(c => c.value === p.value)?.label ??
            (p.input === "boolean" && p.value != null ? (p.value === "true" ? "Yes" : "No") : p.value);
          const output = node("output", [p.mixed ? "Multiple values" : value, p.formula].filter(v => v != null && v !== "").join("\n") || "—", "format-fact");
          output.id = id; label.htmlFor = id;
          row.append(output); panel.append(row); continue;
        }
        let input;
        if (p.choices) {
          input = node("select");
          if (p.mixed) input.append(new Option("Multiple values",""));
          else if (!p.choices.some(c=>c.value===p.value)) input.append(new Option("Stored value " + p.value,p.value));
          for (const c of p.choices) input.append(new Option(c.label,c.value));
        } else if (p.key === "Caption" && p.tab === "Text") {
          input = node("textarea"); input.rows = 3; input.maxLength = 2048;
        } else if (p.value != null || p.mixed) {
          input = node("input");
          input.type = p.input === "boolean" ? "checkbox" : ["size","number","percent"].includes(p.input) ? "number" : p.input === "color" && !p.mixed ? "color" : "text";
          if (p.mixed) input.placeholder = "Multiple values";
          if (p.input === "size") { input.min = 1; input.max = 255; input.step = "0.05"; }
          if (p.input === "percent") { input.min = "0.1"; input.step = "0.1"; }
          if (p.key === "MaxLines") { input.min = "0"; input.step = "1"; }
          if (p.input === "font") input.setAttribute("list","report-fonts");
          if (p.input === "fill") input.placeholder = "Transparent";
        }
        if (input) {
          input.id = id; label.htmlFor = id;
          if (input.type === "checkbox") { input.checked = p.value === "true"; input.indeterminate = Boolean(p.mixed); }
          else input.value = p.value ?? "";
          input.oninput = input.onchange = () => update(p,{value:input.type === "checkbox" ? String(input.checked) : input.value});
          row.append(input);
        } else row.append(node("span"));
        if (p.resultType) {
          const b = button("x+2",()=>formula(p,b),"formula-button"); mark(b,p); row.append(b);
        }
        panel.append(row);
      }
    }
    const linkType = panels.querySelector("select#format-value-HyperlinkType");
    const linkTarget = panels.querySelector("input#format-value-Hyperlink");
    if (linkType && linkTarget) {
      const rule = linkTarget.parentElement.querySelector("button");
      const updateTarget = () => {
        const automatic = ["4","5","6"].includes(linkType.value);
        linkTarget.disabled = automatic;
        if (rule) rule.disabled = automatic;
      };
      linkType.addEventListener("change", updateTarget);
      updateTarget();
    }
    const grow = panels.querySelector("input#format-value-CanGrow");
    const maxLines = panels.querySelector("input#format-value-MaxLines");
    if (grow && maxLines) {
      const toggleLimit = () => { maxLines.disabled = !grow.checked; };
      grow.addEventListener("change", toggleLimit);
      toggleLimit();
    }
    for (const scale of properties.filter(p => p.input === "percent" && p.unscaledTwips > 0 && !readOnly)) {
      const size = properties.find(p => p.key === scale.key.slice("Scale".length));
      const sizeBox = panels.querySelector("#format-value-" + size.key);
      const scaleBox = panels.querySelector("#format-value-" + scale.key);
      function link(from, source, to, target, convert) {
        const sync = () => {
          const value = source.valueAsNumber;
          target.value = source.value === from.value ? to.value :
            Number.isFinite(value) && value > 0 ? String(convert(value)) : "";
          edits.delete(to.key);
        };
        source.addEventListener("input", sync);
        source.addEventListener("change", sync);
      }
      const natural = scale.unscaledTwips;
      link(scale, scaleBox, size, sizeBox, percent => Math.round(natural * percent / 100));
      link(size, sizeBox, scale, scaleBox, twips => Math.round(twips * 1000 / natural) / 10);
    }
    const content = node("div",null,"format-content");
    content.append(tabs,panels);
    activate(pages.keys().next().value,false);
    return {content, edits, activate, active:() => tabs.querySelector('[aria-selected="true"]')?.textContent,
      focus:() => tabs.querySelector('[aria-selected="true"]')?.focus()};

  }
  const body = node("div",null,"format-body");
  const pageHost = node("div",null,"format-page-host");
  const visited = new Map();
  let active;
  function selectPage(index) {
    const page = sections?.find(s => s.section === index);
    if (!visited.has(index)) visited.set(index, makePage(page?.properties ?? model.properties, index));
    const tab = active?.active();
    active = visited.get(index);
    active.activate(tab,false);
    pageHost.replaceChildren(active.content);
    notice.textContent = "";
  }
  if (sections) {
    dialog.classList.add("section-expert");
    const list = node("select",null,"section-picker");
    list.size = Math.max(2,Math.min(10,sections.length));
    list.setAttribute("aria-label","Sections");
    for (const section of sections) list.append(new Option(section.name,String(section.section)));
    list.value = String(initialSection);
    list.onchange = () => selectPage(Number(list.value));
    body.append(list);
  }
  body.append(pageHost); selectPage(initialSection);
  const footer = node("footer"); footer.append(notice);
  if (readOnly || (sections ?? [model]).every(page => page.properties.every(p => p.input === "readonly")))
    footer.append(button("Close",()=>dialog.close(),"primary"));
  else footer.append(button("Cancel",()=>dialog.close()),button("OK",async()=>{
    if (working) return;
    working = true; body.inert = footer.inert = true;
    try {
      const own = [...visited.get(initialSection).edits.values()];
      const others = [...visited].filter(([index,page]) => index !== initialSection && page.edits.size)
        .map(([section,page]) => ({section,properties:[...page.edits.values()]}));
      if (own.length || others.length) await apply(own,others);
      dialog.close();
    } catch (error) { notice.textContent = error.message; }
    finally { working = false; body.inert = footer.inert = false; }
  },"primary"));
  dialog.oncancel = e => { if (working) e.preventDefault(); };
  dialog.onclose = () => returnFocus(dialog, previous, restoreFocus);
  dialog.append(header,body,footer); document.body.append(dialog); dialog.showModal();
  if (sections) body.querySelector("select").focus(); else active.focus();
}
