// Edit Text Object for text in several styles and with embedded fields. The draft is a list of
// paragraph marks, characters and fields. The browser only shows it, so its markup never decides
// what is saved, and typing can never split a field or turn one into text.
export function createTextDraft(paragraphs) {
  const styles = new Map();
  function styled(font, color) {
    const value = {family:font.family, size:font.size, bold:!!font.bold, italic:!!font.italic, underline:!!font.underline, strikeout:!!font.strikeout};
    const key = JSON.stringify([value, color ?? ""]);
    if (!styles.has(key)) styles.set(key, {font:value, color:color ?? "", key});
    return styles.get(key);
  }

  // A mark opens each paragraph. It holds the style that an empty line has.
  // element is the stored run that an item comes from. The report keeps what the editor does not show of it.
  let items = [];
  for (const {runs, source} of paragraphs) {
    const [first] = runs;
    items.push({mark:true, source, style:styled(first.font, first.color), element:first.field == null ? first.element : undefined});
    for (const run of runs) {
      const style = styled(run.font, run.color);
      if (run.field != null) items.push({field:run.field, kind:run.fieldKind ?? undefined, style, element:run.element ?? undefined});
      else for (let i = 0; i < run.text.length; i++) items.push({char:run.text[i], style, element:run.element ?? undefined});
    }
  }
  const undone = [], done = [];
  let typing = false;

  function change(next, selection, isTyping = false) {
    // Text typed in one go is one step.
    if (!isTyping || !typing) done.push({items, selection});
    if (done.length > 200) done.shift();
    undone.length = 0;
    typing = isTyping;
    items = next;
  }
  const markBefore = position => { let i = position - 1; while (!items[i].mark) i--; return i; };

  // The style and the stored run that text typed at a position gets: those of the text before it.
  function at(position) {
    const before = items[position - 1], after = items[position];
    const near = before.mark && after && !after.mark ? after : before;
    return {style:near.style, element:near.field != null ? undefined : near.element};
  }

  function replace(start, end, added, selection, isTyping) {
    const next = [...items.slice(0, start), ...added, ...items.slice(end)];
    const mark = markBefore(start), removed = items[start], lastMark = items.slice(start, end).findLast(item => item.mark);
    // From the start of a line into a later one, only the later one is left. It keeps its alignment and indents.
    if (mark === start - 1 && lastMark && (items[end - 1].mark || items[end] && !items[end].mark) && !added.some(item => item.mark)) next[mark] = lastMark;
    // An empty line keeps the style of the text that was deleted from it.
    else if (end > start && !removed.mark && (!next[mark + 1] || next[mark + 1].mark))
      next[mark] = {...items[mark], style:removed.style, element:removed.field != null ? undefined : removed.element};
    // Without its original, a copy that stands there already is the field. A new one leaves the formulas with it.
    const original = item => next.some(other => other.field != null && !other.copy && other.element === item.element);
    for (const item of added) if (item.copy && !original(item)) {
      const twin = (other, i) => other.copy && other.element === item.element && (i < start || i >= start + added.length);
      const {copy, ...field} = next.find(twin) ?? item;
      next[next.some(twin) ? next.findIndex(twin) : next.indexOf(item)] = field;
    }
    change(next, selection, isTyping);
    return start + added.length;
  }

  return {
    get items() { return items; },
    get end() { return items.length; },
    at, replace,
    // Text with line breaks, as items in one style. A new line continues the paragraph it starts in.
    textItems(text, position, style) {
      const near = at(position), source = items[markBefore(position)].source;
      const element = style && style.key !== near.style.key ? undefined : near.element;
      return [...text.replace(/\r\n?/g, "\n").replace(/[\u0000-\u0008\u000b-\u001f\u007f-\u009f\u2028\u2029]/g, "")].flatMap(c => c === "\n"
        ? [{mark:true, source, style:style ?? near.style}] : [...Array(c.length).keys()].map(i => ({char:c[i], style:style ?? near.style, element})));
    },
    styled,
    // Items to put in once more, in place of a selection. A field leaves its formulas with the original. After Cut, it is the original.
    again(copied, start, end, cut) {
      const kept = new Set(items.filter((item, i) => item.field != null && !item.copy && (i < start || i >= end)).map(item => item.element));
      return copied.map(({copy, ...item}) => ({...item, style:styled(item.style.font, item.style.color),
        ...(item.field != null && item.element != null && (!cut || copy || kept.has(item.element)) ? {copy:true} : {})}));
    },
    restyle(style, changes) { return styled({...style.font, ...changes}, changes.color ?? style.color); },
    format(start, end, changes, selection) {
      change(items.map((item, i) => {
        // The text of a line starts after its mark. An empty line has only the mark to hold a style.
        const line = item.mark && i >= start - 1 && i < Math.max(start, end) && (!items[i + 1] || items[i + 1].mark);
        return line || !item.mark && i >= start && i < end ? {...item, style:this.restyle(item.style, changes)} : item;
      }), selection);
    },
    // Undo and redo return the selection to restore.
    undo(selection) {
      const step = done.pop();
      if (!step) return;
      undone.push({items, selection}); items = step.items; typing = false;
      return step.selection;
    },
    redo(selection) {
      const step = undone.pop();
      if (!step) return;
      done.push({items, selection}); items = step.items; typing = false;
      return step.selection;
    },
    pause() { typing = false; },
    text(start, end) {
      return items.slice(start, end).map(item => item.mark ? "\n" : item.field != null ? "{" + item.field + "}" : item.char).join("");
    },
    paragraphs() {
      const used = new Set(items.filter(item => !item.mark).map(item => item.element));
      const kept = new Set(items.filter(item => item.field != null && !item.copy).map(item => item.element));
      const result = [];
      let last;
      for (const item of items) {
        const run = {font:item.style.font, color:item.style.color};
        if (item.element != null) run.element = item.element;
        if (item.mark) { result.push({source:item.source, mark:item, runs:[]}); last = undefined; continue; }
        const {runs} = result.at(-1);
        if (item.field != null) {
          run.text = ""; run.field = item.field;
          if (item.kind != null) run.fieldKind = item.kind;
          if (item.copy && kept.has(item.element)) run.copy = true;
          runs.push(run); last = undefined;
        } else if (last && last.style === item.style && last.element === item.element) runs.at(-1).text += item.char;
        else { run.text = item.char; runs.push(run); last = item; }
      }
      return result.map(({source, mark, runs}) => {
        if (!runs.length) {
          const blank = {text:"", font:mark.style.font, color:mark.style.color};
          if (mark.element != null && !used.has(mark.element)) { blank.element = mark.element; used.add(mark.element); }
          runs.push(blank);
        }
        return source == null ? {runs} : {source, runs};
      });
    }
  };
}

let textObjectEditors = 0;

export function showTextObjectEditor({model, families, apply, restoreFocus}) {
  const node = (tag, text, name) => {
    const item = document.createElement(tag);
    if (text != null) item.textContent = text;
    if (name) item.className = name;
    return item;
  };
  const clipboardType = "application/x-rptstudio-text", id = Math.random().toString(36).slice(2) + ++textObjectEditors;
  const draft = createTextDraft(model.paragraphs), original = JSON.stringify(draft.paragraphs());
  // The selection runs from anchor to focus, as positions between the items of the draft.
  let anchor = 1, focus = draft.end, pending, composing = false, saving = false;
  const range = () => [Math.min(anchor, focus), Math.max(anchor, focus)];

  const dialog = node("dialog", null, "format-dialog text-object-dialog");
  dialog.setAttribute("aria-labelledby", "text-object-title");
  const header = node("header"), title = node("h2", "Edit Text Object");
  title.id = "text-object-title";
  header.append(title, node("span", model.name, "format-object"));

  const tools = node("div", null, "text-object-tools");
  tools.setAttribute("role", "toolbar");
  tools.setAttribute("aria-label", "Text style");
  const labelled = (text, input) => { const label = node("label", text); label.append(input); tools.append(label); return input; };
  const family = labelled("Font", node("input")), size = labelled("Size", node("input"));
  const fonts = node("datalist");
  fonts.id = "text-object-fonts";
  for (const name of [...new Set([...families, ...model.paragraphs.flatMap(p => p.runs.map(r => r.font.family))])].sort()) fonts.append(new Option("", name));
  family.setAttribute("list", fonts.id); family.maxLength = 128;
  size.type = "number"; size.min = 1; size.max = 255; size.step = .05;
  tools.append(fonts);
  const toggles = {};
  for (const [key, name, letter] of [["bold", "Bold", "B"], ["italic", "Italic", "I"], ["underline", "Underline", "U"]]) {
    const button = toggles[key] = node("button", letter, "text-object-" + key);
    button.type = "button";
    button.setAttribute("aria-label", name);
    button.title = name + " (Ctrl+" + letter + ")";
    // A click leaves the caret in the text, so typing continues in the new style.
    button.onmousedown = event => event.preventDefault();
    button.onclick = () => toggle(key);
    tools.append(button);
  }
  const color = labelled("Color", node("input"));
  color.type = "color";

  const insertion = node("div", null, "text-object-insert"), field = node("select"), insert = node("button", "Insert Field");
  field.setAttribute("aria-label", "Field to insert");
  insert.type = "button";
  for (const [kind, caption] of [["Database", "Database Fields"], ["Formula", "Formula Fields"], ["Group name", "Group Name Fields"], ["Special", "Special Fields"]]) {
    const choices = model.fields.filter(choice => choice.kind === kind);
    if (!choices.length) continue;
    const group = node("optgroup");
    group.label = caption;
    for (const choice of choices) group.append(new Option(choice.source, JSON.stringify([kind, choice.source])));
    field.append(group);
  }
  field.disabled = insert.disabled = !field.options.length;
  insertion.append(field, insert);

  const page = node("div", null, "text-object-page");
  page.contentEditable = "true"; page.spellcheck = false; page.tabIndex = 0;
  page.setAttribute("role", "textbox"); page.setAttribute("aria-multiline", "true");
  page.setAttribute("aria-label", "Text of " + model.name);
  const hint = node("p", "Enter adds a line. Ctrl+Enter applies the text. Escape cancels.", "format-hint");
  hint.id = "text-object-hint";
  page.setAttribute("aria-describedby", hint.id);
  const body = node("div", null, "text-object-body");
  body.append(tools, insertion, page, hint);

  const footer = node("footer"), status = node("p", null, "format-status"), ok = node("button", "OK", "primary"), cancel = node("button", "Cancel");
  status.setAttribute("role", "alert");
  ok.type = cancel.type = "button";
  footer.append(status, ok, cancel);
  dialog.append(header, body, footer);

  function render() {
    const lines = [];
    let line, run, style, position = 0;
    for (const item of draft.items) {
      position++;
      if (item.mark) {
        line = node("div");
        line.dataset.at = line.dataset.end = position;
        look(line, item.style);
        lines.push(line); run = undefined;
        continue;
      }
      line.dataset.end = position;
      if (item.field != null) {
        const chip = node("span", "{" + item.field + "}", "text-object-field");
        chip.contentEditable = "false";
        chip.dataset.at = position - 1;
        look(chip, item.style); line.append(chip); run = undefined;
      } else if (run && style === item.style) run.firstChild.data += item.char;
      else {
        run = node("span", item.char); style = item.style;
        run.dataset.at = position - 1;
        look(run, style); line.append(run);
      }
    }
    // The browser gives a line its height and a place for the caret after a field only before a break.
    for (const item of lines) item.append(node("br"));
    page.replaceChildren(...lines);
    showSelection();
    refresh();
  }
  function look(target, {font, color:ink}) {
    Object.assign(target.style, {fontFamily:JSON.stringify(font.family), fontSize:font.size + "pt", fontWeight:font.bold ? "bold" : "normal",
      fontStyle:font.italic ? "italic" : "normal", color:ink || "#000000",
      textDecoration:[font.underline && "underline", font.strikeout && "line-through"].filter(Boolean).join(" ") || "none"});
  }

  // Between a place in the page and a position in the draft.
  function positionOf(container, offset) {
    if (container === page) return offset < page.childNodes.length ? Number(page.childNodes[offset].dataset.at) : draft.end;
    const line = [...page.childNodes].find(item => item.contains(container));
    if (!line) return;
    if (container === line) {
      const child = line.childNodes[offset];
      return Number(child?.dataset?.at ?? line.dataset.end);
    }
    const run = [...line.childNodes].find(item => item.contains(container));
    if (run.dataset?.at == null) return Number(line.dataset.end);
    const start = Number(run.dataset.at);
    if (run.className) return start + (offset > 0 ? 1 : 0);
    return start + (container.nodeType === Node.TEXT_NODE ? offset : offset ? run.textContent.length : 0);
  }
  function placeOf(position) {
    const line = [...page.childNodes].findLast(item => Number(item.dataset.at) <= position);
    for (const [index, child] of [...line.childNodes].entries()) {
      if (child.dataset?.at == null) return [line, index];
      const start = Number(child.dataset.at);
      if (child.className) { if (position <= start) return [line, index]; }
      else if (position <= start + child.firstChild.length) return [child.firstChild, position - start];
    }
    return [line, line.childNodes.length];
  }
  function showSelection() {
    if (document.activeElement === page) getSelection().setBaseAndExtent(...placeOf(anchor), ...placeOf(focus));
    markSelection();
  }
  // The browser hides the selection of the page while a style control has the focus.
  function markSelection() {
    if (!globalThis.CSS?.highlights) return;
    CSS.highlights.delete("text-object-selection");
    const [start, end] = range();
    if (document.activeElement === page || start === end || !dialog.open) return;
    const marked = new Range();
    marked.setStart(...placeOf(start)); marked.setEnd(...placeOf(end));
    CSS.highlights.set("text-object-selection", new Highlight(marked));
  }
  function readSelection() {
    const selection = getSelection();
    if (composing || !page.contains(selection.anchorNode) || !page.contains(selection.focusNode)) return;
    const from = positionOf(selection.anchorNode, selection.anchorOffset), to = positionOf(selection.focusNode, selection.focusOffset);
    if (from == null || to == null || from === anchor && to === focus) return;
    anchor = from; focus = to; pending = undefined;
    draft.pause();
    refresh();
  }

  function selectedStyles() {
    const [start, end] = range();
    if (start === end) return [pending ?? draft.at(start).style];
    const styles = new Set(draft.items.slice(start, end).filter(item => !item.mark).map(item => item.style));
    return styles.size ? [...styles] : [draft.at(start).style];
  }
  function refresh() {
    const styles = selectedStyles();
    const common = read => styles.every(style => read(style) === read(styles[0])) ? read(styles[0]) : undefined;
    if (document.activeElement !== family) family.value = common(style => style.font.family) ?? "";
    if (document.activeElement !== size) size.value = common(style => style.font.size) ?? "";
    color.value = (common(style => style.color) || "#000000").toLowerCase();
    for (const [key, button] of Object.entries(toggles)) button.setAttribute("aria-pressed", String(common(style => style.font[key]) ?? "mixed"));
  }
  function setStyle(changes) {
    const [start, end] = range();
    status.textContent = "";
    if (start === end) {
      pending = draft.restyle(pending ?? draft.at(start).style, changes);
      // An empty line has a style of its own.
      const before = draft.items[start - 1], after = draft.items[start];
      if (before.mark && (!after || after.mark)) { draft.format(start, end, changes, [anchor, focus]); render(); }
      else refresh();
      return;
    }
    draft.format(start, end, changes, [anchor, focus]);
    render();
  }
  function toggle(key) { setStyle({[key]:!selectedStyles().every(style => style.font[key])}); }
  function setSize() {
    if (!size.checkValidity()) { status.textContent = "Use a size from 1 to 255 points, in steps of 0.05."; return false; }
    if (!size.value) { refresh(); return true; }
    if (!selectedStyles().every(style => style.font.size === Number(size.value))) setStyle({size:Number(size.value)});
    status.textContent = "";
    return true;
  }
  function setFamily() {
    const value = family.value.trim();
    if (value && !selectedStyles().every(style => style.font.family === value)) setStyle({family:value});
  }
  family.onchange = setFamily;
  size.onchange = setSize;
  color.onchange = () => setStyle({color:color.value.toUpperCase()});

  function put(start, end, added, isTyping = false) {
    const caret = draft.replace(start, end, added, [anchor, focus], isTyping);
    anchor = focus = caret;
    if (!isTyping) pending = undefined;
    status.textContent = "";
    render();
    page.querySelector('[data-at="' + (draft.items.slice(0, caret).findLastIndex(item => item.mark) + 1) + '"]')?.scrollIntoView({block:"nearest"});
  }
  function type(text, start, end) {
    put(start, end, draft.textItems(text, start, pending ?? (start < end && !draft.items[start].mark ? draft.items[start].style : undefined)), true);
  }
  insert.onclick = () => {
    const [kind, source] = JSON.parse(field.value), [start, end] = range();
    page.focus();
    put(start, end, [{field:source, kind, style:pending ?? draft.at(start).style}]);
  };

  // One character for the reader can be more than one in the text, such as a letter with a separate accent.
  function neighbor(position, step) {
    if (step < 0 ? position <= 1 : position >= draft.end) return position;
    let from = position, to = position;
    if (step < 0) while (draft.items[from - 1].char != null) from--;
    else while (draft.items[to]?.char != null) to++;
    if (from === to) return position + step;
    const parts = [...new Intl.Segmenter().segment(draft.text(from, to))];
    return position + step * parts.at(step < 0 ? -1 : 0).segment.length;
  }
  function deletion(event) {
    const [start, end] = range();
    if (start < end) return [start, end];
    if (event.inputType === "deleteContentBackward") return [neighbor(start, -1), start];
    if (event.inputType === "deleteContentForward") return [start, neighbor(start, 1)];
    // A word or the rest of a line: the browser knows where it ends.
    const target = event.getTargetRanges()[0];
    const from = target && positionOf(target.startContainer, target.startOffset), to = target && positionOf(target.endContainer, target.endOffset);
    return from != null && to != null && from < to ? [from, to] : event.inputType.endsWith("Backward") ? [neighbor(start, -1), start] : [start, neighbor(start, 1)];
  }
  page.addEventListener("beforeinput", event => {
    if (event.inputType === "insertCompositionText") return;
    event.preventDefault();
    if (composing || saving) return;
    readSelection();
    const [start, end] = range();
    if (event.inputType === "insertText" && event.data) type(event.data, start, end);
    else if (event.inputType === "insertParagraph" || event.inputType === "insertLineBreak") type("\n", start, end);
    else if (event.inputType === "historyUndo") travel("undo");
    else if (event.inputType === "historyRedo") travel("redo");
    else if (event.inputType.startsWith("delete")) {
      const [from, to] = deletion(event);
      if (from < to) put(from, to, []);
    }
  });
  page.addEventListener("compositionstart", () => { readSelection(); composing = true; });
  page.addEventListener("compositionend", event => {
    composing = false;
    const [start, end] = range();
    if (event.data) type(event.data, start, end); else render();
  });
  function travel(direction) {
    const selection = draft[direction]([anchor, focus]);
    if (!selection) return;
    [anchor, focus] = selection.map(position => Math.min(position, draft.end));
    pending = undefined;
    render();
  }

  for (const name of ["copy", "cut"]) page.addEventListener(name, event => {
    event.preventDefault();
    readSelection();
    const [start, end] = range();
    if (start === end) return;
    event.clipboardData.setData("text/plain", draft.text(start, end));
    event.clipboardData.setData(clipboardType, JSON.stringify({id, cut:name === "cut", items:draft.items.slice(start, end)}));
    if (name === "cut") put(start, end, []);
  });
  page.addEventListener("paste", event => {
    event.preventDefault();
    readSelection();
    const [start, end] = range(), copied = event.clipboardData.getData(clipboardType);
    if (!copied) {
      const text = event.clipboardData.getData("text/plain");
      if (text) put(start, end, draft.textItems(text, start, pending));
      return;
    }
    // Text from this dialog keeps its styles and its fields. From another text object, a field comes
    // along only when this report has it. It never becomes text.
    const {id:from, cut, items} = JSON.parse(copied), missing = new Set();
    const {source} = draft.items.slice(0, start).findLast(item => item.mark);
    const added = from === id ? draft.again(items, start, end, cut) : items.flatMap(item => {
      const style = draft.styled(item.style.font, item.style.color);
      if (item.mark) return {mark:true, source, style};
      if (item.char != null) return {char:item.char, style};
      const choice = model.fields.find(f => f.source === item.field && (item.kind == null || f.kind === item.kind));
      if (!choice) { missing.add(item.field); return []; }
      return {field:choice.source, kind:choice.kind, style};
    });
    if (added.length) put(start, end, added);
    if (missing.size) status.textContent = "Not pasted, because this report cannot insert it: " + [...missing].join(", ") + ".";
  });
  page.addEventListener("dragstart", event => event.preventDefault());
  page.addEventListener("focus", () => { showSelection(); refresh(); });
  page.addEventListener("blur", markSelection);

  dialog.addEventListener("keydown", event => {
    const command = (event.ctrlKey || event.metaKey) && !event.altKey, key = event.key.toLowerCase();
    if (command && ["a", "b", "c", "i", "u", "v", "x", "y", "z"].includes(key)) {
      // These belong to the dialog. The workbench would otherwise undo the report or open a panel.
      event.stopPropagation();
      if (event.target !== page || event.isComposing) return;
      const own = {b:() => toggle("bold"), i:() => toggle("italic"), u:() => toggle("underline"),
        z:() => travel(event.shiftKey ? "redo" : "undo"), y:() => travel("redo")}[key];
      if (own) { event.preventDefault(); readSelection(); own(); }
    } else if (command && event.key === "Enter") { event.preventDefault(); event.stopPropagation(); save(); }
    else if (event.key === "Enter" && (event.target === family || event.target === size)) {
      event.preventDefault();
      if (event.target === family) setFamily(); else if (!setSize()) return;
      page.focus();
    } else if (!command && !event.altKey && !/^F\d+$/.test(event.key)) event.stopPropagation();
  });

  async function save() {
    if (saving) return;
    if (!setSize()) { size.focus(); return; }
    setFamily();
    const paragraphs = draft.paragraphs();
    if (JSON.stringify(paragraphs) === original) { dialog.close(); return; }
    saving = true; body.inert = footer.inert = true;
    try { await apply(paragraphs); dialog.close(); }
    catch (error) {
      body.inert = footer.inert = false;
      page.focus();
      status.textContent = error.message;
    } finally { saving = false; }
  }
  ok.onclick = save;
  cancel.onclick = () => dialog.close();
  dialog.oncancel = event => { if (saving) event.preventDefault(); };
  document.addEventListener("selectionchange", readSelection);
  dialog.onclose = () => {
    document.removeEventListener("selectionchange", readSelection);
    globalThis.CSS?.highlights?.delete("text-object-selection");
    dialog.remove();
    restoreFocus();
  };
  document.body.append(dialog);
  dialog.showModal();
  render();
  page.focus();
}
