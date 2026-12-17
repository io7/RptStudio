// Standalone browser undo/redo history for RptStudio.Web.
// VS Code owns undo/redo through its custom-editor host instead of this stack.
export function createWebHistory({state, byId, editorHost, docs, design, editCount, setDocument}) {
  const undoSteps = [], redoSteps = [];
  let webState, savedWebRevision;

  function hasChanges() {
    return state.file && (docs.get("")?.revision !== savedWebRevision || editCount() > 0);
  }

  // A picture rebind can add a native field declaration and shift the IDs of pending
  // edits. Keep each edit map with the file and layout it addresses.
  function update(gesture) {
    const changes = JSON.stringify(design());
    const changed = webState && (webState.file !== state.file || webState.changes !== changes);
    if (changed) {
      if (webState.gesture && webState.gesture !== gesture) endGesture(webState.gesture);
      // Only the first change of an Edit Text Object session keeps the state before it.
      if (!gesture || webState.gesture !== gesture) undoSteps.push(webState);
      if (!gesture) {
        if (undoSteps.length > 12) undoSteps.shift();
        redoSteps.length = 0;
      }
    }
    webState = {
      file: state.file,
      model: docs.get(""),
      changes,
      id: state.selected?.id,
      scope: byId("scope").value,
      gesture: changed ? gesture : webState?.gesture
    };
    byId("undo").disabled = state.busy || !undoSteps.length;
    byId("redo").disabled = state.busy || !!webState.gesture || !redoSteps.length;
  }

  // An Edit Text Object session that ended at its starting caption leaves no undo step.
  function endGesture(gesture) {
    if (!webState || webState.gesture !== gesture) return;
    webState.gesture = undefined;
    const step = undoSteps.at(-1);
    if (step?.file === webState.file && step.changes === webState.changes) undoSteps.pop();
    else {
      redoSteps.length = 0;
      if (undoSteps.length > 12) undoSteps.shift();
    }
    byId("undo").disabled = state.busy || !undoSteps.length;
    byId("redo").disabled = state.busy || !redoSteps.length;
  }

  function step(from, to) {
    if (state.busy || !from.length) return;
    to.push(webState);
    const next = from.pop();
    webState = undefined;
    setDocument(next.file, next.model, next.id, next.scope, JSON.parse(next.changes));
  }

  function openDocument(input, model) {
    undoSteps.length = redoSteps.length = 0;
    webState = undefined;
    savedWebRevision = model.revision;
    setDocument(input, model);
  }

  function markSaved(revision) {
    savedWebRevision = revision;
    webState = undefined;
  }

  byId("undo").onclick = () => step(undoSteps, redoSteps);
  byId("redo").onclick = () => step(redoSteps, undoSteps);
  if (!editorHost) document.addEventListener("keydown", event => {
    if (document.querySelector("dialog[open]")) return;
    if (!(event.ctrlKey || event.metaKey) || event.altKey || event.target.closest("input, textarea, [contenteditable=true]")) return;
    const key = event.key.toLowerCase();
    if (key !== "z" && key !== "y") return;
    event.preventDefault();
    if (key === "y" || event.shiftKey) step(redoSteps, undoSteps);
    else step(undoSteps, redoSteps);
  });

  return {update, endGesture, openDocument, markSaved, hasChanges};
}
