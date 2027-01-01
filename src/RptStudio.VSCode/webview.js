'use strict';
(() => {
  const vscode = acquireVsCodeApi();
  const pending = new Map();
  let generation = 0, last = {}, next = 0, restore, canvas;
  const updatePrint = createPrintPreview((action, value) => {
    const requestId = ++next;
    return new Promise((resolve,reject) => {
      pending.set(requestId, {resolve,reject});
      vscode.postMessage({type:'print', action, value, requestId});
    });
  }, () => vscode.postMessage({type:'print', action:'close'}));
  function insert(message) {
    const requestId = ++next;
    return new Promise((resolve,reject) => {
      pending.set(requestId, {resolve,reject});
      vscode.postMessage({...message, generation, requestId});
    });
  }
  globalThis.rptStudioHost = {
    extended:false,
    createCanvas(options) {
      canvas = createAuthoringCanvas({...options,
        requestMode:extended => vscode.postMessage({type:'compatibility',generation,extended})});
      return canvas;
    },
    start(callback) { restore = callback; vscode.postMessage({type:'ready'}); },
    // Every change goes to the host at once, so a save, Save All from another tab, a backup
    // or Close never has to ask this view (which may be hidden) for pending text. gesture
    // names the Edit Text Object session; the host keeps its changes in one undo step.
    changed(state, gesture) {
      if (!generation) return;
      const patches = [];
      for (const group of Object.keys(state)) {
        const prev = last[group] ?? {}, current = state[group];
        for (const id of new Set([...Object.keys(prev), ...Object.keys(current)])) {
          if (JSON.stringify(prev[id]) !== JSON.stringify(current[id])) patches.push({group,id,value:current[id] ?? null});
        }
      }
      last = state;
      if (patches.length) vscode.postMessage(typeof gesture === 'string' ? {type:'edit',generation,patches,gesture} : {type:'edit',generation,patches});
    },
    endGesture(gesture) { if (generation && typeof gesture === 'string') vscode.postMessage({type:'gestureEnd',gesture,generation}); },
    insert(control) { return insert({type:'insert', control}); },
    insertGroup(group) { return insert({type:'insertGroup', group}); },
    insertCrossTab(crossTab) { return insert({type:'insertCrossTab', crossTab}); },
    insertSummary(summary) { return insert({type:'insertSummary', summary}); },
    deleteControl(id, scope) { return insert({type:'deleteControl', id, scope}); },
    setDrawingDestination(destination) { return insert({type:'setDrawingDestination', destination}); },
    setSubreportLinks(links,target) { return insert({type:'setSubreportLinks',links,target}); },
    inspectFormat(target) { return insert({type:'inspectFormat', target}); },
    inspectText(target) { return insert({type:'inspectText', target}); },
    setTextContent(content) { return insert({type:'setTextContent', content}); },
    checkObjectFormat(format) { return insert({type:'checkObjectFormat', format}); },
    setPrintDateAndTime(setting, selection) { return insert({type:'setPrintDateAndTime', setting, selection}); },
    insertRunningTotal(total, selection) { return insert({type:'insertRunningTotal', total, selection}); },
    setRunningTotal(change, selection) { return insert({type:'setRunningTotal', change, selection}); },
    setGroupOrder(change) { return insert({type:'setGroupOrder', change}); },
    setRecordSort(change) { return insert({type:'setRecordSort', change}); },
    setParameter(change, selection) { return insert({type:'setParameter', change, selection}); },
    // Fetch or Import for a parameter's list of values. It resolves with the new rows, or with nothing when cancelled.
    parameterList(kind, request) { return insert({type:'parameterList', kind, request}); },
    setObjectFormat(format) { return insert({type:'setObjectFormat', format}); },
    setScript(script) { return insert({type:'setScript', script}); },
    checkScript(script) { return insert({type:'checkScript', script}); },
    setDatabasePictureField(binding) { return insert({type:'setDatabasePictureField', binding}); },
    row(scope, data) {
      const requestId = ++next;
      return new Promise((resolve,reject) => {
        pending.set(requestId, {resolve,reject});
        vscode.postMessage({type:'row', scope, data, requestId});
      });
    },
    checkSuppress(id, formula) {
      const requestId = ++next;
      return new Promise((resolve,reject) => {
        pending.set(requestId, {resolve,reject});
        vscode.postMessage({type:'checkSuppress', id, formula, requestId});
      });
    },
    checkFormat(id, formula) {
      const requestId = ++next;
      return new Promise((resolve,reject) => {
        pending.set(requestId, {resolve,reject});
        vscode.postMessage({type:'checkFormat', id, formula, requestId});
      });
    },
    preview(id, measure) {
      const requestId = ++next;
      return new Promise((resolve,reject) => {
        pending.set(requestId, {resolve,reject});
        vscode.postMessage({type:'preview', id, measure, requestId});
      });
    }
  };
  window.addEventListener('message', event => {
    const msg = event.data;
    if (msg.type === 'document' || msg.type === 'compatibility') {
      globalThis.rptStudioHost.extended = msg.extended === true;
      canvas.setMode(globalThis.rptStudioHost.extended);
    }
    if (msg.type === 'document') {
      generation = 0; last = msg.edits; updatePrint(msg.layout);
      restore(msg.name, msg.layout, msg.edits, msg.selection);
      generation = msg.generation;
    } else if (msg.type === 'previewResult' || msg.type === 'insertResult') {
      const item = pending.get(msg.requestId);
      if (item) {
        pending.delete(msg.requestId);
        if (msg.error) item.reject(new Error(msg.error)); else item.resolve(msg.result);
      }
    }
  });
})();
