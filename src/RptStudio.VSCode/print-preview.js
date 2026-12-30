'use strict';
const path = require('node:path');
const {run} = require('./engine');
const {writeReport, subreportRequest} = require('./document');

function printPreview(doc, vscode, chooseSqlServer) {
  let root, active, refreshing, pendingRefresh, printing, revision = 0;
  const tabs = new Map();
  function openMain(tab) {
    root = active = tab;
    tabs.clear(); tabs.set(tab.id,tab);
  }
  function visiblePage(tab, page, newMain = false) {
    const visible = newMain ? [tab] : [...tabs.values()];
    return {...page, activeTab:tab.id, refreshError:newMain ? undefined : root.refreshError,
      tabs:visible.map(t => ({id:t.id,caption:t.caption})),
      links:tab.links.flatMap((link,index) => link.page === page.number ? [{...link,target:undefined,index}] : [])};
  }
  return async (action, value) => {
    if (action === 'close' || action === 'cancel') {
      revision++;
      pendingRefresh = undefined;
      refreshing?.cancel();
      if (action === 'close') { root = active = undefined; tabs.clear(); }
      return root?.refreshError;
    }
    if (action === 'cancel-print') { printing?.cancel(); return; }
    if (action === 'accept-refresh') {
      if (!pendingRefresh || value !== revision) throw new Error('This refresh is no longer available.');
      const {main,error} = pendingRefresh;
      pendingRefresh = undefined;
      if (error) {
        if (root) root.refreshError = error.message;
        throw error;
      }
      openMain(main);
      return;
    }
    const loadingRows = ['sqlite','sqlserver','saved'].includes(action);
    if (loadingRows || action === 'render' || action === 'load') {
      const current = ++revision;
      pendingRefresh = undefined;
      refreshing?.cancel();
      const source = new vscode.CancellationTokenSource();
      refreshing = source;
      try {
        if (doc.layout.legacyArchive) throw new Error('Print preview is unavailable for this legacy archive.');
        if (action === 'load') {
          const chosen = await vscode.window.showOpenDialog({canSelectMany:false, filters:{'JSON data':['json']},
            defaultUri:vscode.Uri.file(path.dirname(doc.uri.fsPath)), title:'Open print preview data'});
          if (!chosen?.length || current !== revision) return;
          if ((await vscode.workspace.fs.stat(chosen[0])).size > 8*1024*1024) throw new Error('Choose up to 8 MiB of preview data.');
          return new TextDecoder('utf-8', {fatal:true}).decode(await vscode.workspace.fs.readFile(chosen[0]));
        }
        const data = typeof value === 'string' ? value : value?.data;
        const ranges = typeof value === 'string' ? {} : value?.ranges;
        if (typeof data !== 'string' || Buffer.byteLength(data) > 8*1024*1024) throw new Error('Choose up to 8 MiB of preview data.');
        let sqlitePath, report, sqlServer;
        if (action === 'sqlserver') {
          sqlServer = await chooseSqlServer(doc.layout,source.token);
          if (!sqlServer || current !== revision) return;
        }
        if (action === 'sqlite') {
          const chosen = await vscode.window.showOpenDialog({canSelectMany:false, filters:{'SQLite databases':['sqlite','sqlite3','db']},
            defaultUri:vscode.Uri.file(path.dirname(doc.uri.fsPath)), title:'Refresh from SQLite'});
          if (!chosen?.length || current !== revision) return;
          if (chosen[0].scheme !== 'file') throw new Error('Choose a local SQLite database.');
          sqlitePath = chosen[0].fsPath;
        }
        const result = await doc.print(data,ranges,sqlitePath,source.token,action === 'saved', bytes => { report = bytes; },sqlServer);
        if (current !== revision) return;
        const pdf = Buffer.from(result.pdf, 'base64');
        const first = await run('print-page', pdf, 1, source.token);
        if (current !== revision) return;
        const main = {id:'main',caption:'Main report',path:[],page:1,pdf,report,links:result.links ?? [],
          data:result.refreshedData ?? data,saved:action === 'saved',warnings:result.warnings};
        // A Cancel click can cross the completed worker reply on its way to the webview.
        // Only the view knows whether it accepted the reply before cancellation.
        if (loadingRows) pendingRefresh = {main};
        else openMain(main);
        return {...visiblePage(main,first,true), refreshId:current, warnings:result.warnings, tableGuide:result.tableGuide, ranges:result.ranges,
          refreshedData:result.refreshedData, savedRowCount:result.savedRowCount, savedRowsMessage:result.refreshMessage ?? result.savedRowsMessage};
      } catch (error) {
        // All tabs use the same preview data. Only a new main report replaces it.
        if (!error?.message?.trim()) error = new Error('The preview could not refresh.');
        if (current === revision && loadingRows) {
          // Defer the export block until the view accepts the failure, just like a new page.
          pendingRefresh = {error};
          return {refreshId:current};
        }
        if (current === revision && root) root.refreshError = error.message;
        throw error;
      } finally {
        if (refreshing === source) refreshing = undefined;
        source.dispose();
      }
    }
    if (!active) throw new Error('Prepare a print preview first.');
    if (action === 'page' && Number.isInteger(value)) {
      const current = revision, tab = active;
      const page = await run('print-page', tab.pdf, value);
      if (current !== revision || tab !== active) return;
      tab.page = page.number;
      return visiblePage(tab,page);
    }
    if (action === 'drill' || action === 'tab' || action === 'close-tab') {
      let tab;
      const previous = active;
      if (action === 'drill') {
        const link = Number.isInteger(value) && previous.links[value];
        if (!link || link.page !== previous.page) throw new Error('Choose a subreport on this page.');
        const id = previous.id+'/'+value;
        tab = tabs.get(id) ?? {id,caption:link.caption,parent:previous.id,path:[...previous.path,link.target],page:1};
      } else {
        tab = tabs.get(action === 'close-tab' ? previous.parent : value);
        if (!tab) throw new Error('Choose an open report tab.');
      }
      const current = ++revision;
      let pdf = tab.pdf, links = tab.links, warnings = tab.warnings;
      if (!pdf) {
        const request = subreportRequest(root.data, tab.path, root.saved);
        const result = await run('print-subreport',root.report,request);
        pdf = Buffer.from(result.pdf,'base64'); links = result.links; warnings = result.warnings;
      }
      if (current !== revision) return;
      const page = await run('print-page',pdf,tab.page);
      if (current !== revision) return;
      if (action === 'close-tab') {
        for (const id of tabs.keys()) if (id === previous.id || id.startsWith(previous.id+'/')) tabs.delete(id);
      }
      // Retain the main PDF and the visible child. Other tabs keep their linked values and page.
      if (previous !== root && previous !== tab) { delete previous.pdf; delete previous.links; }
      Object.assign(tab,{pdf,links:links ?? [],warnings}); tabs.set(tab.id,tab); active = tab;
      return {...visiblePage(tab,page),warnings};
    }
    if (action === 'printers') return run('print-queues',Buffer.alloc(0));
    if (action === 'print-job') {
      if (root.refreshError) throw new Error('Refresh the main report before printing.');
      if (printing) throw new Error('Wait for the job that is being printed.');
      const {printer,pages,copies,fitToPage} = value ?? {};
      if (typeof printer !== 'string' || typeof pages !== 'string' || !Number.isInteger(copies)) throw new Error('Choose a printer, pages and copies.');
      const source = printing = new vscode.CancellationTokenSource();
      const current = revision;
      let outcome;
      try {
        outcome = await run('print-job',active.pdf,{printer,title:path.parse(doc.uri.fsPath).name,pages,copies,collate:true,fitToPage:fitToPage === true},source.token);
      } catch (error) {
        if (current === revision) throw error;
        outcome = {state:'problem',message:error.message};
      } finally {
        printing = undefined;
        source.dispose();
      }
      // The user may have left the preview. The result must still reach them.
      if (current !== revision) {
        const show = outcome.state === 'problem' ? vscode.window.showErrorMessage : vscode.window.showInformationMessage;
        void show.call(vscode.window,outcome.message);
        return;
      }
      return outcome;
    }
    if (action === 'export') {
      if (root.refreshError) throw new Error('Refresh the main report before saving a PDF.');
      const snapshot = active.pdf, current = revision;
      const stem = path.parse(doc.uri.fsPath).name+(active === root ? '' : '-subreport');
      const target = await vscode.window.showSaveDialog({title:'Save printed PDF', filters:{PDF:['pdf']},
        defaultUri:vscode.Uri.file(path.join(path.dirname(doc.uri.fsPath), stem+'.pdf'))});
      if (!target || current !== revision || root.refreshError) return;
      if (target.scheme !== 'file' || path.extname(target.fsPath).toLowerCase() !== '.pdf') throw new Error('Choose a local file with the .pdf extension.');
      await writeReport(target.fsPath, snapshot, null);
      return;
    }
    throw new Error('Unknown print preview action.');
  };
}

module.exports = {printPreview};
