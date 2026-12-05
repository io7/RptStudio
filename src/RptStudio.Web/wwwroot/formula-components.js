// Each pane has one tab stop. Double-click or Enter inserts at the last source selection.
export function createFormulaComponents(source, vocabulary, references) {
  const panel = document.createElement("div");
  panel.className = "formula-components";
  const groups = [...(references ?? []), ...(vocabulary ?? [])];
  const actions = document.createElement("div"), hint = document.createElement("span"), apply = document.createElement("button");
  actions.className = "formula-component-actions"; hint.textContent = "Double-click or press Enter to insert.";
  apply.type = "button"; apply.textContent = "Insert"; apply.disabled = true;
  actions.append(hint, apply);
  let selected;
  apply.onclick = () => { if (selected != null) insert(selected); };
  const picker = document.createElement("div"); picker.className = "component-pane-picker";
  picker.setAttribute("role", "group"); picker.setAttribute("aria-label", "Formula components");
  panel.append(picker);
  const panes = ["Report Fields", "Functions", "Operators"].map(title => {
    const section = document.createElement("section"), heading = document.createElement("h3"), tree = document.createElement("div");
    heading.textContent = title; tree.className = "formula-tree";
    tree.setAttribute("role", "tree"); tree.setAttribute("aria-label", title);
    tree.title = "Double-click or press Enter to insert";
    section.append(heading, tree); panel.append(section);
    const tab = document.createElement("button"); tab.type = "button"; tab.textContent = title;
    tab.onclick = () => activate(title);
    picker.append(tab); return {title, tree, section, tab};
  });
  function activate(title) {
    for (const pane of panes) {
      pane.tab.setAttribute("aria-pressed", String(pane.title === title));
      pane.section.toggleAttribute("data-active", pane.title === title);
    }
    selected = undefined; apply.disabled = true;
    for (const item of panel.querySelectorAll('[aria-selected="true"]')) item.removeAttribute("aria-selected");
  }
  panel.append(actions);
  function insert(text) {
    const start = source.selectionStart, end = source.selectionEnd;
    if (source.maxLength >= 0 && source.value.length - (end - start) + text.length > source.maxLength) return;
    source.focus();
    // Native editing keeps the insertion in the textarea's undo history.
    if (!document.execCommand("insertText", false, text)) {
      source.setRangeText(text, start, end, "end");
      source.dispatchEvent(new Event("input", {bubbles:true}));
    }
    const caret = start + text.length - (text.endsWith("()") ? 1 : 0);
    source.setSelectionRange(caret, caret);
  }
  function populate(tree, choices, empty) {
    tree.replaceChildren();
    tree.onclick = tree.ondblclick = tree.onkeydown = null;
    let current;
    const row = (name, inner) => {
      const item = document.createElement("div"), label = document.createElement("span");
      item.setAttribute("role", "treeitem"); item.setAttribute("aria-label", name);
      item.tabIndex = -1; label.textContent = name; item.append(label);
      if (inner) item.append(inner);
      return item;
    };
    function focus(item) {
      if (current) { current.tabIndex = -1; current.removeAttribute("aria-selected"); }
      for (const other of panel.querySelectorAll('[aria-selected="true"]')) other.removeAttribute("aria-selected");
      current = item; item.tabIndex = 0; item.setAttribute("aria-selected", "true"); item.focus();
      selected = item.dataset.insert; apply.disabled = selected == null;
    }
    function expand(item, open) {
      item.setAttribute("aria-expanded", String(open)); item.lastElementChild.hidden = !open;
    }
    for (const group of choices) {
      const list = document.createElement("div"); list.setAttribute("role","group");
      const category = row(group.name, list);
      for (const component of group.items) {
        const leaf = row(component.name);
        leaf.dataset.insert = component.insert; leaf.title = component.insert.trim(); list.append(leaf);
      }
      expand(category, false); tree.append(category);
    }
    current = tree.firstElementChild;
    if (!current) { const hint = document.createElement("span"); hint.className = "formula-empty"; hint.textContent = empty; tree.append(hint); return; }
    current.tabIndex = 0;
    function hit(e) { return e.target.closest('[role="treeitem"]'); }
    tree.onclick = e => {
      const item = hit(e); if (!item) return;
      focus(item);
      if (item.hasAttribute("aria-expanded")) { if (e.detail < 2) expand(item, item.getAttribute("aria-expanded") === "false"); }
      else if (e.detail === 0) insert(item.dataset.insert);
    };
    tree.ondblclick = e => {
      const item = hit(e); if (item?.dataset.insert != null) { e.preventDefault(); insert(item.dataset.insert); }
    };
    tree.onkeydown = e => {
      const item = hit(e); if (!item) return;
      const open = item.getAttribute("aria-expanded"), isGroup = open != null;
      const visible = [...tree.querySelectorAll('[role="treeitem"]')].filter(n => !n.closest("[hidden]"));
      const i = visible.indexOf(item);
      switch (e.key) {
        case "ArrowDown": focus(visible[Math.min(i + 1, visible.length - 1)]); break;
        case "ArrowUp": focus(visible[Math.max(i - 1, 0)]); break;
        case "Home": focus(visible[0]); break;
        case "End": focus(visible[visible.length - 1]); break;
        case "ArrowRight":
          if (open === "false") expand(item, true);
          else if (isGroup) focus(item.lastElementChild.firstElementChild);
          break;
        case "ArrowLeft":
          if (open === "true") expand(item, false);
          else if (!isGroup) focus(item.parentElement.parentElement);
          break;
        case "Enter": case " ":
          if (isGroup) expand(item, open === "false"); else insert(item.dataset.insert);
          break;
        default: return;
      }
      e.preventDefault(); e.stopPropagation();
    };
  }
  function update(syntax, kind, name) {
    selected = undefined; apply.disabled = true;
    const custom = kind === "Custom function";
    activate(custom ? "Functions" : "Report Fields");
    const self = kind === "Formula field" ? "{@" + name + "}" : custom ? name + "()" : null;
    for (const {title, tree} of panes) {
      const contents = groups.filter(g => g.pane === title && (!g.syntax || g.syntax === syntax) &&
        (!custom || title !== "Report Fields" && !g.reportOnly)).map(g => ({
          name:g.name, items:g.items.filter(i => !self || i.insert.toLowerCase() !== self.toLowerCase())
        })).filter(g => g.items.length);
      populate(tree, contents, custom && title === "Report Fields" ? "Pass report fields as function arguments." : "No fields in this report.");
    }
  }
  return {panel, update};
}
