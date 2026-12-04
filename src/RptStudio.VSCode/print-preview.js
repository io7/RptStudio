'use strict';
const vscode = require('vscode');
const path = require('node:path');
const {run} = require('./engine');
const {writeReport} = require('./document');

function printPreview(doc) {
  let pdf, refreshing, revision = 0;
  return async (action, value) => {
    if (action === 'close' || action === 'cancel') {
      revision++;
      refreshing?.cancel();
      if (action === 'close') pdf = undefined;
      return;
    }
    if (action === 'render' || action === 'sqlite' || action === 'saved') {
      if (doc.layout.legacyArchive) throw new Error('Print preview is unavailable for this legacy archive.');
      const data = typeof value === 'string' ? value : value?.data;
      const ranges = typeof value === 'string' ? {} : value?.ranges;
      if (typeof data !== 'string' || Buffer.byteLength(data) > 8*1024*1024) throw new Error('Choose up to 8 MiB of preview data.');
      const current = ++revision;
      refreshing?.cancel();
      const source = new vscode.CancellationTokenSource();
      refreshing = source;
      try {
        let sqlitePath;
        if (action === 'sqlite') {
          const chosen = await vscode.window.showOpenDialog({canSelectMany:false, filters:{'SQLite databases':['sqlite','sqlite3','db']},
            defaultUri:vscode.Uri.file(path.dirname(doc.uri.fsPath)), title:'Refresh from SQLite'});
          if (!chosen?.length || current !== revision) return;
          if (chosen[0].scheme !== 'file') throw new Error('Choose a local SQLite database.');
          sqlitePath = chosen[0].fsPath;
        }
        const result = await doc.print(data,ranges,sqlitePath,source.token,action === 'saved');
        if (current !== revision) return;
        const snapshot = Buffer.from(result.pdf, 'base64');
        const first = await run('print-page', snapshot, 1, source.token);
        if (current !== revision) return;
        pdf = snapshot;
        return {...first, warnings:result.warnings, tableGuide:result.tableGuide, ranges:result.ranges,
          refreshedData:result.refreshedData, savedRowCount:result.savedRowCount, savedRowsMessage:result.savedRowsMessage};
      } finally {
        if (refreshing === source) refreshing = undefined;
        source.dispose();
      }
    }
    if (action === 'load') {
      const chosen = await vscode.window.showOpenDialog({canSelectMany:false, filters:{'JSON data':['json']},
        defaultUri:vscode.Uri.file(path.dirname(doc.uri.fsPath)), title:'Open print preview data'});
      if (!chosen?.length) return;
      if ((await vscode.workspace.fs.stat(chosen[0])).size > 8*1024*1024) throw new Error('Choose up to 8 MiB of preview data.');
      return new TextDecoder('utf-8', {fatal:true}).decode(await vscode.workspace.fs.readFile(chosen[0]));
    }
    if (!pdf) throw new Error('Prepare a print preview first.');
    if (action === 'page' && Number.isInteger(value)) return run('print-page', pdf, value);
    if (action === 'export') {
      const snapshot = pdf;
      const target = await vscode.window.showSaveDialog({title:'Save printed PDF', filters:{PDF:['pdf']},
        defaultUri:vscode.Uri.file(path.join(path.dirname(doc.uri.fsPath), path.parse(doc.uri.fsPath).name+'.pdf'))});
      if (!target) return;
      if (target.scheme !== 'file' || path.extname(target.fsPath).toLowerCase() !== '.pdf') throw new Error('Choose a local file with the .pdf extension.');
      await writeReport(target.fsPath, snapshot, null);
      return;
    }
    throw new Error('Unknown print preview action.');
  };
}

module.exports = {printPreview};
