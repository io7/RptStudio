'use strict';
const vscode = require('vscode');
const path = require('node:path');
const fs = require('node:fs');
const {randomBytes} = require('node:crypto');
const {Report} = require('./document');
const {printPreview} = require('./print-preview');
const {run, MAX_FILE} = require('./engine');
const viewType = 'rptstudio.design';
function activate(context) {
  const events = new vscode.EventEmitter();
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
  const requests = new Map();
  let next = 0;
  function show(doc, selection) {
    if (!doc.panel) return;
    doc.generation = (doc.generation ?? 0) + 1;
    return doc.panel.webview.postMessage({type:'document', generation:doc.generation, name:path.basename(doc.uri.fsPath),
      layout:doc.layout, edits:doc.edits, selection});
  }
  async function flush(doc) {
    if (!doc.ready || !doc.panel?.visible) return;
    const id = ++next;
    await new Promise((resolve,reject) => {
      const timer = setTimeout(() => { requests.delete(id); reject(new Error('The report editor did not respond. Try saving again.')); }, 5000);
      requests.set(id, {doc,done:()=>{clearTimeout(timer); requests.delete(id); resolve();}});
      doc.panel.webview.postMessage({type:'flush',requestId:id}).then(sent => { if (!sent) requests.get(id)?.done(); }, () => requests.get(id)?.done());
    });
  }
  const provider = {
    onDidChangeCustomDocument: events.event,
    async openCustomDocument(uri, info, token) {
      if (uri.scheme !== 'file') throw new Error('RptStudio opens local files on the extension host.');
      let backup;
      if (info.backupId) {
        const key = vscode.Uri.parse(info.backupId);
        if ((await vscode.workspace.fs.stat(key)).size > MAX_FILE + 36) throw new Error('Invalid report backup size.');
        backup = Buffer.from(await vscode.workspace.fs.readFile(key));
      }
      return Report.open(uri, backup, token);
    },
    async resolveCustomEditor(doc, panel) {
      doc.panel = panel;
      const web = panel.webview;
      const bridge = vscode.Uri.joinPath(media, 'host.js');
      web.options = {enableScripts:true, localResourceRoots:[media]};
      const nonce = randomBytes(18).toString('base64');
      const uri = file => web.asWebviewUri(vscode.Uri.joinPath(media, file)).toString();
      const policy = "default-src 'none'; style-src " + web.cspSource + " 'unsafe-inline'; script-src 'nonce-" + nonce + "'; img-src data:;";
      const print = printPreview(doc);
      const nativeCommands = {
        insert: msg => ['Insert ' + msg.control.kind, insertControl(msg.control, doc.epoch)],
        insertGroup: msg => ['Insert group', doc.insertGroup(msg.group, doc.epoch)],
        insertSummary: msg => ['Add group summary', doc.insertSummary(msg.summary, doc.epoch)],
        deleteControl: msg => ['Delete control', doc.deleteControl(msg.id, msg.scope ?? '', doc.epoch)],
        setSubreportLink: msg => [(msg.link.action ?? 'Change') + ' subreport link', doc.setSubreportLink(msg.link, doc.epoch)],
        setSubreportLinks: msg => ['Change subreport links', doc.setSubreportLinks(msg.links, msg.target, doc.epoch)],
        setObjectFormat: msg => ['Format object', doc.setObjectFormat(msg.format, doc.epoch)],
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
      const onMessage = web.onDidReceiveMessage(async msg => {
        try {
          if (msg?.type === 'ready') { doc.ready = true; await show(doc); }
          else if (msg?.type === 'edit' && msg.generation === doc.generation) {
            const change = doc.change(msg.patches, doc.epoch);
            if (change) events.fire({document:doc, label:'Edit report control',
              undo:async()=>{ change.undo(); await show(doc); }, redo:async()=>{ change.redo(); await show(doc); }});
          } else if (Object.hasOwn(nativeCommands, msg?.type)) {
            if (msg.generation !== doc.generation) throw new Error('This report view is out of date. Select the control again.');
            const [label, pending] = nativeCommands[msg.type](msg);
            const change = await pending;
            if (!change) { await web.postMessage({type:'insertResult',requestId:msg.requestId}); return; }
            const {selection} = change;
            events.fire({document:doc, label,
              undo:async()=>{ await change.undo(); await show(doc, change.undoSelection); },
              redo:async()=>{ await change.redo(); await show(doc, selection); }});
            await show(doc, selection);
            await web.postMessage({type:'insertResult',requestId:msg.requestId});
          } else if (msg?.type === 'flushed' && requests.get(msg.requestId)?.doc === doc) requests.get(msg.requestId).done();
          else if (msg?.type === 'inspectFormat' || msg?.type === 'checkObjectFormat') {
            if (msg.generation !== doc.generation) throw new Error('The report changed. Reopen the Format Editor.');
            const result = msg.type === 'inspectFormat' ? await doc.queryFormat('inspect-format', msg.target)
              : await doc.queryFormat('check-object-format', msg.format);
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
              if ((await vscode.workspace.fs.stat(chosen[0])).size > 256*1024) throw new Error('Choose a JSON file of 256 KiB or less.');
              const data = Buffer.from(await vscode.workspace.fs.readFile(chosen[0])).toString('utf8');
              result = await doc.preview(msg.id, data, 'preview-grid', msg.measure);
            }
            await web.postMessage({type:'previewResult',requestId:msg.requestId,result});
          }
        } catch (err) {
          if (Object.hasOwn(nativeCommands, msg?.type)) await web.postMessage({type:'insertResult',requestId:msg.requestId,error:err.message});
          else if (msg?.type === 'preview' || msg?.type === 'row' || msg?.type === 'print' || msg?.type === 'checkSuppress' || msg?.type === 'checkFormat' || msg?.type === 'checkScript' || msg?.type === 'inspectFormat' || msg?.type === 'checkObjectFormat') await web.postMessage({type:'previewResult',requestId:msg.requestId,error:err.message});
          else { void vscode.window.showErrorMessage(err.message); await show(doc); }
        }
      });
      panel.onDidDispose(() => {
        void print('close'); onMessage.dispose(); doc.panel = undefined; doc.ready = false;
        for (const item of requests.values()) if (item.doc === doc) item.done();
      });
      web.html = template.replace('<head>', '<head><meta http-equiv="Content-Security-Policy" content="' + policy + '">')
        .replace('href="studio.css"', 'href="' + uri('studio.css') + '"')
        .replace('<script type="module" src="studio.js"></script>', '<script nonce="' + nonce + '" src="' + web.asWebviewUri(bridge) + '"></script><script nonce="' + nonce + '" type="module" src="' + uri('studio.js') + '"></script>')
        .replace('<body>', '<body class="vscode-editor">').replace('Opening sample…','Opening report…');
    },
    async saveCustomDocument(doc, token) { await flush(doc); await doc.save(doc.uri,true,token); },
    async saveCustomDocumentAs(doc, target, token) {
      if (target.scheme !== 'file') throw new Error('Choose a local file on the extension host.');
      await flush(doc); await doc.save(target,target.toString() === doc.uri.toString(),token);
    },
    async revertCustomDocument(doc, token) { await doc.revert(token); await show(doc); },
    async backupCustomDocument(doc, info, token) {
      await flush(doc);
      await vscode.workspace.fs.writeFile(info.destination, await doc.backup(token));
      return {id:info.destination.toString(), delete:()=>vscode.workspace.fs.delete(info.destination)};
    }
  };
  context.subscriptions.push(events,vscode.window.registerCustomEditorProvider(viewType, provider,
    {webviewOptions:{retainContextWhenHidden:true},supportsMultipleEditorsPerDocument:false}));
}
module.exports = {activate};
