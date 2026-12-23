// Inline caption editing (Edit Text Object) and caption synchronization across canvas,
// outline, object picker and sidebar label field.
export function createTextEditor({
  state, byId, element, editorHost, labels, canvasItems, outlineItems, formatTargets, objectList,
  currentText, outlineText, objectLabel, isTextObject, singleLine, select, notify, updateActions, endWebGesture
}) {
  let textEdit;
  let textEditCount = 0;
  const textEditPrefix = Math.random().toString(36).slice(2);

  window.addEventListener("blur", () => {
    // A workbench command can undo a caption while its tab is in the background.
    if (editorHost && textEdit) editorHost.endGesture(textEdit.gesture);
  });

  // The sidebar label field and Edit Text Object both change a caption here. The edit goes
  // into the labels map, so the host's existing edit, undo and save path writes it.
  function setCaption(obj, value, gesture) {
    storeCaption(obj, value === obj.text ? undefined : value, gesture);
  }

  // stored is the pending label: undefined shows the caption stored in the report again.
  function storeCaption(obj, stored, gesture) {
    if (stored === undefined) labels.delete(obj.id); else labels.set(obj.id, stored);
    const value = currentText(obj);
    const item = canvasItems.get(obj);
    if (item) {
      (item.querySelector(".turned") ?? item).textContent = value;
      item.title = (obj.name || obj.kind) + (value ? " · " + value : "");
      if (!state.preview) item.classList.toggle("single-line", singleLine(obj));
    }
    const entry = outlineItems.get(obj);
    if (entry) {
      entry.textContent = outlineText(obj);
      entry.setAttribute("aria-label", objectLabel(obj));
    }
    const index = String(objectList.indexOf(obj));
    const option = [...byId("object-picker").options].find(choice => choice.value === index);
    if (option) option.textContent = objectLabel(obj);
    if (state.captionField?.obj === obj && state.captionField.input.isConnected) {
      if (state.captionField.input.value !== value) state.captionField.input.value = value;
      state.captionField.reset.disabled = !labels.has(obj.id);
    }
    notify(); updateActions(gesture);
  }

  // The session still edits the item and the caption it opened on.
  function textEditIsCurrent(session) {
    return !state.busy && !state.preview && state.layout === session.layout && byId("scope").value === session.scope
      && canvasItems.get(session.obj) === session.item && session.item.isConnected && labels.get(session.obj.id) === session.applied;
  }

  // Puts the text of the box into the labels map, as the sidebar field does for each keystroke.
  function applyTextEdit(session) {
    if (textEdit !== session || !textEditIsCurrent(session)) return;
    const {obj, editor, original} = session;
    // A text area reports line breaks as LF. Text that is unchanged keeps its own breaks (CRLF),
    // and new breaks follow the convention of the caption.
    const typed = editor.value;
    const text = typed === original.replace(/\r\n?/g, "\n") ? original : original.includes("\r") ? typed.replace(/\n/g, "\r\n") : typed;
    const stored = text === original ? session.label : text === obj.text ? undefined : text;
    if (labels.get(obj.id) === stored) return;
    storeCaption(obj, stored, session.gesture);
    editor.classList.toggle("single-line", singleLine(obj));
    session.applied = stored;
  }

  // mode "commit" keeps the typed text, "cancel" (Escape) puts back the caption from before the
  // session, also a blank one or one with CRLF line breaks, and "drop" (a rerender) leaves the
  // edits as they are, because the typed text is already in them.
  function endTextEdit(mode, restoreFocus) {
    const session = textEdit;
    if (!session) return;
    if (mode === "commit") applyTextEdit(session);
    textEdit = undefined;
    const {obj, item, editor, opener} = session;
    editor.remove();
    item.style.visibility = "";
    if (mode === "cancel" && textEditIsCurrent(session) && labels.get(obj.id) !== session.label) {
      storeCaption(obj, session.label, session.gesture);
      session.applied = session.label;
    }
    // The host can now drop the undo step of a session that ended where it started.
    if (editorHost) editorHost.endGesture?.(session.gesture); else endWebGesture(session.gesture);
    if (!restoreFocus || !document.hasFocus()) return;
    const target = opener?.isConnected && opener !== item && opener.offsetWidth ? opener : item;
    if (target.isConnected) target.focus({preventScroll:true});
  }

  // Edit Text Object (Crystal Reports): edit the caption in place on the canvas, with no dialog.
  // Every keystroke goes into the labels map at once, so the first change marks the report
  // dirty and Save, Save All, a backup or Close always see the typed text. All changes of one
  // session are one undo step. Ctrl+Enter or moving focus away ends the session, Escape puts
  // back the caption the object had before it. Enter starts a new paragraph.
  function editTextObject(obj, opener) {
    if (state.busy || state.preview || !state.layout || state.layout.legacyArchive || !isTextObject(obj) || !formatTargets.has(obj)) return;
    const item = canvasItems.get(obj);
    if (item?.tagName !== "BUTTON" || !item.isConnected) return;
    endTextEdit("commit", false);
    if (state.selected !== obj) select(obj);
    let hint = byId("inline-text-hint");
    if (!hint) {
      hint = element("span");
      hint.id = "inline-text-hint";
      hint.hidden = true;
      document.body.append(hint);
    }
    hint.textContent = obj.canEditParagraphs ? "Enter adds a line. Ctrl+Enter applies the text. Escape cancels."
      : "Enter applies the text. Escape cancels.";
    const editor = element(obj.canEditParagraphs ? "textarea" : "input", undefined, "inline-text-editor");
    editor.id = "inline-text-editor";
    editor.maxLength = 2048;
    editor.spellcheck = false;
    editor.setAttribute("aria-label", "Text of " + (obj.name || obj.kind));
    editor.setAttribute("aria-describedby", hint.id);
    editor.style.cssText = item.style.cssText;
    editor.style.color = getComputedStyle(item).color;
    editor.style.transform = "";
    editor.classList.toggle("single-line", item.classList.contains("single-line"));
    const original = currentText(obj);
    editor.value = original;
    // label is the pending label when the session started (undefined: the stored caption).
    // applied is the pending label that this session wrote last.
    const label = labels.get(obj.id);
    const session = {obj, item, editor, original, opener, layout: state.layout, scope: byId("scope").value, label, applied: label,
      gesture: textEditPrefix + ":" + (++textEditCount)};
    textEdit = session;
    item.after(editor);
    item.style.visibility = "hidden";
    editor.addEventListener("input", () => applyTextEdit(session));
    editor.addEventListener("keydown", event => {
      const command = event.ctrlKey || event.metaKey;
      if (event.isComposing) {
        event.stopPropagation();
      } else if (command && !event.altKey && ["z", "y", "c", "x", "v"].includes(event.key.toLowerCase())) {
        // The focused text box owns Undo and the clipboard. A deferred workbench Copy can
        // otherwise read the next selection after the caption changes.
        event.stopPropagation();
      } else if (event.key === "Escape") {
        event.preventDefault(); event.stopPropagation();
        endTextEdit("cancel", true);
      } else if (event.key === "Enter" && (command || !obj.canEditParagraphs) && !event.altKey && !event.shiftKey) {
        event.preventDefault(); event.stopPropagation();
        endTextEdit("commit", true);
      } else if ((!command && !event.altKey && !/^F\d+$/.test(event.key)) || (event.shiftKey && event.key === "F10")) {
        // Keep editing keys (Delete, Enter, the menu key) away from the band and item handlers.
        // Shortcuts with Ctrl or Alt (Save, Undo) and function keys still reach the host.
        event.stopPropagation();
      }
    });
    editor.addEventListener("contextmenu", event => event.stopPropagation());
    editor.addEventListener("blur", () => {
      // The typed text is already in the edits. A blur because the window or the VS Code
      // workbench took focus (another tab, a dialog, Save All) keeps the box open.
      if (textEdit !== session || !document.hasFocus()) return;
      endTextEdit("commit", false);
      setTimeout(() => {
        const active = document.activeElement;
        if (document.hasFocus() && (!active || active === document.body) && item.isConnected) item.focus({preventScroll:true});
      });
    });
    // Focus after the menu key event has finished, so its Enter cannot reach the new field.
    setTimeout(() => {
      if (textEdit !== session) return;
      editor.focus({preventScroll:true});
      editor.select();
      editor.scrollIntoView({block:"nearest", inline:"nearest"});
    });
  }

  return {setCaption, editTextObject, endTextEdit};
}
