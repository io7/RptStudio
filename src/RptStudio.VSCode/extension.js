'use strict';
const vscode = require('vscode');
const path = require('node:path');
const fs = require('node:fs');
const {randomBytes} = require('node:crypto');
const {Report} = require('./document');
const {upgradeCopy} = require('./upgrade-copy');
const {printPreview} = require('./print-preview');
const {newReportFromSqlServer, chooseSqlServer} = require('./sql-server');
const {fillParameterList} = require('./parameter-lists');
const {run, MAX_FILE, MAX_CLOCKS} = require('./engine');
const viewType = 'rptstudio.design';
// The undo label of a Parameter Fields command, such as "Rename parameter field".
const parameterCommand = change => ({Create:'Create', Edit:'Edit', Rename:'Rename', Delete:'Delete'})[change?.action] ?? 'Change';
async function newReportFromSqlite() {
  try {
    const [database] = await vscode.window.showOpenDialog({
      title:'Choose a SQLite database', canSelectMany:false,
      filters:{'SQLite databases':['sqlite','sqlite3','db']}
    }) ?? [];
    if (!database) return;
    if (database.scheme !== 'file') throw new Error('Choose a local SQLite database.');
    const schema = await run('sqlite-schema', Buffer.alloc(0), database.fsPath);
    const selected = await vscode.window.showQuickPick(schema.tables.map(table => ({
      label:table.name, table,
      description:table.columns.length === 1 ? '1 field' : table.columns.length+' fields'
    })), {
      title:'Choose a table', ignoreFocusOut:true, placeHolder:schema.skipped
        ? 'Only supported tables are shown. The report saves field definitions only.'
        : 'The report saves the field definitions. Load rows in Print preview.'
    });
    if (!selected) return;
    const {name, columns, skipped} = selected.table;
    const choices = columns.map(column => ({
      label:column.name, description:column.type, picked:columns.length <= 256, column
    }));
    let fields;
    do {
      const title = fields ? 'Select between 1 and 256 fields to continue' : 'Choose fields from '+name;
      if (fields) {
        const selectedFields = new Set(fields);
        for (const item of choices) item.picked = selectedFields.has(item);
      }
      fields = await vscode.window.showQuickPick(choices, {
        title, canPickMany:true, ignoreFocusOut:true, placeHolder:'Choose up to 256 fields.' +
          (skipped ? ' Hidden or unsupported columns omitted ('+skipped+').' : '')
      });
      if (!fields) return;
    } while (!fields.length || fields.length > 256);
    const target = await vscode.window.showSaveDialog({
      title:'Create report from SQLite', filters:{'Crystal report':['rpt']},
      defaultUri:vscode.Uri.file(path.join(path.dirname(database.fsPath), 'Report.rpt'))
    });
    if (!target) return;
    if (target.scheme !== 'file') throw new Error('Choose a local file on the extension host.');
    await run('new-sqlite-report', Buffer.alloc(0), {
      target:target.fsPath, database:database.fsPath, table:name, columns:fields.map(f => f.column)
    });
    await vscode.commands.executeCommand('vscode.openWith', target, viewType);
  } catch (err) { void vscode.window.showErrorMessage(err.message); }
}

function activate(context) {
  const events = new vscode.EventEmitter();
  context.subscriptions.push(vscode.commands.registerCommand('rptstudio.upgradeCopy', async () => {
    try { await upgradeCopy(vscode, run, viewType); }
    catch (err) { void vscode.window.showErrorMessage(err.message); }
  }));
  context.subscriptions.push(vscode.commands.registerCommand('rptstudio.newReportFromSqlite', newReportFromSqlite));
  context.subscriptions.push(vscode.commands.registerCommand('rptstudio.newReportFromSqlServer', () => newReportFromSqlServer()));
  context.subscriptions.push(vscode.commands.registerCommand('rptstudio.newReport', async () => {
    const folder = vscode.workspace.workspaceFolders?.find(f => f.uri.scheme === 'file');
    const target = await vscode.window.showSaveDialog({
      title:'Create blank report', filters:{'Crystal report':['rpt']},
      defaultUri:folder && vscode.Uri.joinPath(folder.uri, 'Report.rpt')
    });
    if (!target) return;
    try {
      if (target.scheme !== 'file') throw new Error('Choose a local file on the extension host.');
      await run('new-report', Buffer.alloc(0), target.fsPath);
      await vscode.commands.executeCommand('vscode.openWith', target, viewType);
    } catch (err) { void vscode.window.showErrorMessage(err.message); }
  }));
  const media = vscode.Uri.joinPath(context.extensionUri, 'media');
  const template = fs.readFileSync(path.join(context.extensionPath, 'media', 'index.html'), 'utf8');
  // A workspace, report or webview request cannot opt a user in to Extended mode.
  const configuration = () => vscode.workspace.getConfiguration('rptstudio');
  const extended = () => configuration().inspect('compatibilityMode')?.globalValue === 'extended';
  const withMode = edit => ({...edit, allowDiagonalLines:extended()});
  function show(doc, selection) {
    if (!doc.panel) return;
    doc.generation = (doc.generation ?? 0) + 1;
    return doc.panel.webview.postMessage({type:'document', generation:doc.generation, name:path.basename(doc.uri.fsPath),
      layout:doc.layout, edits:doc.edits, selection, extended:extended()});
  }
  // A live caption makes the working copy dirty immediately. Register its undo step when it
  // ends, so Escape or typing back to the original cannot leave an empty step in the history.
  function clearUnchangedCaption(doc) {
    if (!doc.canClearCaption || doc.cleanRequest) return;
    // workspace.save addresses every editor for this URI, including a clean editor with its own buffer.
    if (vscode.window.tabGroups.all.some(group => group.tabs.some(tab =>
      tab.input?.uri?.toString() === doc.uri.toString() && tab.input.viewType !== viewType))) return;
    const request = {version:doc.editVersion, epoch:doc.epoch};
    doc.cleanRequest = request;
    // The API clears the dirty flag through the save provider for this specific report.
    // At its saved history position no file write is necessary.
    void vscode.workspace.save(doc.uri).finally(() => {
      if (doc.cleanRequest === request) {
        doc.cleanRequest = undefined;
        if (doc.editVersion !== request.version || doc.epoch !== request.epoch) clearUnchangedCaption(doc);
      }
    }).catch(() => {});
  }
  function record(doc, label, step, undo, redo) {
    const below = doc.newest;
    doc.newest = step;
    events.fire({document:doc, label,
      undo:async () => { doc.newest = below; await undo(); clearUnchangedCaption(doc); },
      redo:async () => { doc.newest = step; await redo(); clearUnchangedCaption(doc); }});
  }
  function finishCaption(doc, gesture, clear = true) {
    const ended = doc.endGesture(gesture);
    if (!ended) return;
    if (ended.unchanged) {
      if (clear) clearUnchangedCaption(doc);
      return true;
    } else {
      const change = ended.entry;
      record(doc, 'Edit text object', change,
        async () => { if (change.undo()) await show(doc); }, async () => { if (change.redo()) await show(doc); });
    }
  }
  const provider = {
    onDidChangeCustomDocument: events.event,
    async openCustomDocument(uri, info, token) {
      if (uri.scheme !== 'file') throw new Error('RptStudio opens local files on the extension host.');
      let backup;
      if (info.backupId) {
        const key = vscode.Uri.parse(info.backupId);
        if ((await vscode.workspace.fs.stat(key)).size > 2 * MAX_FILE + MAX_CLOCKS + 44) throw new Error('Invalid report backup size.');
        backup = Buffer.from(await vscode.workspace.fs.readFile(key));
      }
      const doc = await Report.open(uri, backup, token);
      doc.fromBackup = !!backup;
      return doc;
    },
    async resolveCustomEditor(doc, panel) {
      doc.panel = panel;
      const web = panel.webview;
      const bridge = vscode.Uri.joinPath(media, 'host.js');
      web.options = {enableScripts:true, localResourceRoots:[media]};
      const nonce = randomBytes(18).toString('base64');
      const uri = file => web.asWebviewUri(vscode.Uri.joinPath(media, file)).toString();
      const policy = "default-src 'none'; style-src " + web.cspSource + " 'unsafe-inline'; script-src 'nonce-" + nonce + "'; img-src data:;";
      const print = printPreview(doc, vscode, chooseSqlServer);
      const nativeCommands = {
        insert: msg => ['Insert ' + msg.control.kind, insertControl(withMode(msg.control), doc.epoch)],
        insertGroup: msg => ['Insert group', doc.insertGroup(msg.group, doc.epoch)],
        insertCrossTab: msg => ['Insert cross-tab', doc.insertCrossTab(msg.crossTab, doc.epoch)],
        insertSummary: msg => ['Add group summary', doc.insertSummary(msg.summary, doc.epoch)],
        deleteControl: msg => ['Delete control', doc.deleteControl(msg.id, msg.scope ?? '', doc.epoch)],
        setSubreportLink: msg => [(msg.link.action ?? 'Change') + ' subreport link', doc.setSubreportLink(msg.link, doc.epoch)],
        setSubreportLinks: msg => ['Change subreport links', doc.setSubreportLinks(msg.links, msg.target, doc.epoch)],
        setPrintDateAndTime: msg => ['Set print date and time', doc.setPrintDateAndTime(msg.setting, msg.selection, doc.epoch)],
        insertRunningTotal: msg => ['Create running total', doc.insertRunningTotal(msg.total, msg.selection, doc.epoch)],
        setRunningTotal: msg => [parameterCommand(msg.change) + ' running total', doc.setRunningTotal(msg.change, msg.selection, doc.epoch)],
        setGroupOrder: msg => ['Change group order', doc.setGroupOrder(msg.change, doc.epoch)],
        setRecordSort: msg => ['Change record sorts', doc.setRecordSort(msg.change, doc.epoch)],
        setParameter: msg => [parameterCommand(msg.change) + ' parameter field', doc.setParameter(msg.change, msg.selection, doc.epoch)],
        setTextContent: msg => ['Edit text object', doc.setTextContent(msg.content, doc.epoch)],
        setObjectFormat: msg => ['Format object', doc.setObjectFormat(withMode(msg.format), doc.epoch)],
        setScript: msg => ['Edit report script', doc.setScript(msg.script, doc.epoch)],
        setDatabasePictureField: msg => ['Change picture field', doc.setDatabasePictureField(msg.binding, doc.epoch)],
        setDrawingDestination: msg => ['Change drawing destination', doc.setDrawingDestination(msg.destination, doc.epoch)]
      };
      async function insertControl(control, epoch) {
        const subreport = control.kind === 'Subreport' && !control.createSubreport;
        if (!subreport && control.kind !== 'Picture') return doc.insert(control, epoch);
        const what = subreport ? 'report' : 'picture';
        const limit = subreport ? 16 : 4;
        const chosen = await vscode.window.showOpenDialog({canSelectMany:false,
          filters:subreport ? {'Crystal reports':['rpt']} : {'Pictures':['png','jpg','jpeg','bmp']},
          title:subreport ? 'Insert subreport' : 'Insert picture'});
        if (!chosen?.length) return;
        if (chosen[0].scheme !== 'file') throw new Error(`Choose a local ${what} on the extension host.`);
        const handle = await fs.promises.open(chosen[0].fsPath, 'r');
        try {
          const info = await handle.stat();
          if (!info.isFile() || info.size < 1 || info.size > limit * 1024 * 1024)
            throw new Error(`Choose a ${what} of ${limit} MiB or less.`);
          const bytes = Buffer.alloc(info.size);
          let offset = 0;
          while (offset < bytes.length) {
            const {bytesRead} = await handle.read(bytes, offset, bytes.length-offset, offset);
            if (!bytesRead) throw new Error(`The ${what} changed while it was being opened.`);
            offset += bytesRead;
          }
          const data = bytes.toString('base64');
          return doc.insert(subreport ? {...control, report:data, reportName:path.basename(chosen[0].fsPath)}
            : {...control, image:data}, epoch);
        } finally { await handle.close(); }
      }
      const sendMode = () => web.postMessage({type:'compatibility',extended:extended()});
      const onConfiguration = vscode.workspace.onDidChangeConfiguration(event => {
        if (event.affectsConfiguration('rptstudio.compatibilityMode') && doc.ready) void sendMode();
      });
      const onMessage = web.onDidReceiveMessage(async msg => {
        let interruptedCaption = false;
        try {
          if (msg?.type === 'ready') { doc.ready = true; await show(doc); }
          else if (msg?.type === 'compatibility' && msg.generation === doc.generation) {
            try {
              await configuration().update('compatibilityMode', msg.extended === true ? 'extended' : 'sap', vscode.ConfigurationTarget.Global);
            } finally { await sendMode(); }
          } else if (msg?.type === 'edit' && msg.generation === doc.generation) {
            const gesture = typeof msg.gesture === 'string' ? msg.gesture : undefined;
            if (doc.gesture && doc.gesture.id !== gesture) interruptedCaption = finishCaption(doc, doc.gesture.id, false);
            const change = doc.change(msg.patches, doc.epoch, gesture, extended());
            if (change && gesture) {
              doc.inlineDirty = true;
              events.fire({document:doc});
            } else if (change) record(doc, 'Edit report control', change,
              async()=>{ if (change.undo()) await show(doc); }, async()=>{ if (change.redo()) await show(doc); });
          } else if (msg?.type === 'gestureEnd' && msg.generation === doc.generation) {
            finishCaption(doc, msg.gesture);
          } else if (Object.hasOwn(nativeCommands, msg?.type)) {
            if (msg.generation !== doc.generation) throw new Error('This report view is out of date. Select the control again.');
            interruptedCaption = finishCaption(doc, doc.gesture?.id, false);
            const [label, pending] = nativeCommands[msg.type](msg);
            const change = await pending;
            if (!change) { await web.postMessage({type:'insertResult',requestId:msg.requestId}); return; }
            const {selection} = change;
            record(doc, label, change,
              async()=>{ await change.undo(); await show(doc, change.undoSelection); },
              async()=>{ await change.redo(); await show(doc, selection); });
            await show(doc, selection);
            await web.postMessage({type:'insertResult',requestId:msg.requestId});
          } else if (msg?.type === 'inspectFormat' || msg?.type === 'checkObjectFormat') {
            if (msg.generation !== doc.generation) throw new Error('The report changed. Reopen the Format Editor.');
            const result = msg.type === 'inspectFormat' ? await doc.queryFormat('inspect-format', msg.target)
              : await doc.queryFormat('check-object-format', withMode(msg.format));
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          }
          else if (msg?.type === 'inspectText') {
            if (msg.generation !== doc.generation) throw new Error('The report changed. Reopen Edit Text Object.');
            const result = await doc.queryFormat('inspect-text', msg.target);
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          }
          else if (msg?.type === 'parameterList') {
            // The list goes back to the dialog. The report changes only when the dialog's OK saves it.
            const result = await fillParameterList(msg.kind, msg.request);
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          }
          else if (msg?.type === 'checkScript') {
            if (msg.generation !== doc.generation) throw new Error('Reopen the workshop for the current report.');
            const result = await doc.checkScript(msg.script);
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          }
          else if (msg?.type === 'checkSuppress') {
            if (typeof msg.id !== 'string' || typeof msg.formula !== 'string' || Buffer.byteLength(msg.formula) > 65534)
              throw new Error('Use a formula of up to 65534 UTF-8 bytes.');
            const result = await doc.checkSuppress(msg.id, msg.formula);
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          } else if (msg?.type === 'checkFormat') {
            if (typeof msg.id !== 'string' || typeof msg.formula !== 'string' || Buffer.byteLength(msg.formula) > 65534)
              throw new Error('Use a formula of up to 65534 UTF-8 bytes.');
            const result = await doc.checkFormat(msg.id, msg.formula);
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          } else if (msg?.type === 'row') {
            if (typeof msg.scope !== 'string' || typeof msg.data !== 'string' || Buffer.byteLength(msg.data) > 256*1024)
              throw new Error('Use a JSON row of 256 KiB or less.');
            const result = await doc.preview(msg.scope, msg.data, 'preview-row');
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          } else if (msg?.type === 'print') {
            const result = await print(msg.action, msg.value);
            if (msg.action !== 'close') await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          } else if (msg?.type === 'preview') {
            if (!doc.ids.has(msg.id)) throw new Error('Choose a cross-tab.');
            const chosen = await vscode.window.showOpenDialog({canSelectMany:false, filters:{'JSON rows':['json']}, title:'Choose cross-tab preview rows'});
            let result;
            if (chosen?.length) {
              if ((await vscode.workspace.fs.stat(chosen[0])).size > 1024*1024) throw new Error('Choose a JSON file of 1 MiB or less.');
              const data = Buffer.from(await vscode.workspace.fs.readFile(chosen[0])).toString('utf8');
              result = await doc.preview(msg.id, data, 'preview-grid', msg.measure);
            }
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          }
        } catch (err) {
          if (Object.hasOwn(nativeCommands, msg?.type)) await web.postMessage({type:'insertResult',requestId:msg.requestId,error:err.message});
          else if (msg?.type === 'preview' || msg?.type === 'row' || msg?.type === 'print' || msg?.type === 'checkSuppress' || msg?.type === 'checkFormat' || msg?.type === 'checkScript' || msg?.type === 'inspectFormat' || msg?.type === 'inspectText' || msg?.type === 'checkObjectFormat' || msg?.type === 'parameterList') await web.postMessage({type:'previewResult',requestId:msg.requestId,error:err.message});
          else { void vscode.window.showErrorMessage(err.message); await show(doc); }
        } finally {
          // Wait for the command to record a real change. A cancellation, rejection
          // or no-op may have ended the caption without creating a history entry.
          if (interruptedCaption) clearUnchangedCaption(doc);
        }
      });
      panel.onDidDispose(() => {
        void print('close'); onMessage.dispose(); onConfiguration.dispose(); doc.panel = undefined; doc.ready = false;
      });
      web.html = template.replace('<head>', '<head><meta http-equiv="Content-Security-Policy" content="' + policy + '">')
        .replace('href="studio.css"', 'href="' + uri('studio.css') + '"')
        .replace('<script type="module" src="studio.js"></script>', '<script nonce="' + nonce + '" src="' + web.asWebviewUri(bridge) + '"></script><script nonce="' + nonce + '" type="module" src="' + uri('studio.js') + '"></script>')
        .replace('<body>', '<body class="vscode-editor">').replace('Opening sample…','Opening report…');
    },
    // Save, Save All from another tab, a backup and Close read the document. They never wait
    // for a (possibly hidden) webview, because it has already sent each edit.
    async saveCustomDocument(doc, token) {
      const request = doc.cleanRequest;
      if (request && !request.handled) {
        request.handled = true;
        if (!doc.canClearCaption || request.version !== doc.editVersion || request.epoch !== doc.epoch)
          throw new vscode.CancellationError();
        doc.inlineDirty = false;
        return;
      }
      await doc.saveLatest(doc.uri, true, token, () => finishCaption(doc, doc.gesture?.id, false));
    },
    async saveCustomDocumentAs(doc, target, token) {
      if (target.scheme !== 'file') throw new Error('Choose a local file on the extension host.');
      await doc.saveLatest(target, target.toString() === doc.uri.toString(), token, () => finishCaption(doc, doc.gesture?.id, false));
    },
    async revertCustomDocument(doc, token) {
      await doc.revert(token);
      doc.savedNewest = doc.newest = undefined; doc.inlineDirty = doc.fromBackup = false;
      await show(doc);
    },
    async backupCustomDocument(doc, info, token) {
      await vscode.workspace.fs.writeFile(info.destination, await doc.backup(token));
      return {id:info.destination.toString(), delete:()=>vscode.workspace.fs.delete(info.destination)};
    }
  };
  context.subscriptions.push(events,vscode.window.registerCustomEditorProvider(viewType, provider,
    {webviewOptions:{retainContextWhenHidden:true},supportsMultipleEditorsPerDocument:false}));
}
module.exports = {activate};
