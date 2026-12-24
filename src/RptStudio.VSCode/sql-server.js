'use strict';
const vscode = require('vscode');
const {run} = require('./engine');

// A moment after a prompt closes, VS Code hands the focus back to the report. A prompt that opened in
// the meantime would close again, so every prompt that follows another one sets ignoreFocusOut.

// The webview can ask for a picker. Only native prompts can authorize a connection.
async function chooseSqlServer(layout, token) {
  const required = layout && new Set(layout.databaseFields);
  if (layout && (!required.size || required.size > 256 || layout.subreports?.length ||
      new Set([...required].map(f => f.split('.')[0])).size !== 1))
    throw new Error('SQL Server preview needs one table or view with up to 256 fields and no subreports.');
  const connected = await connectSqlServer(token);
  if (!connected) return;
  const {connection, catalog} = connected;
  const choices = [];
  for (const table of catalog) {
    const columns = required ? table.columns.filter(c => required.has(table.name+'.'+c.name)) : table.columns;
    if (required && columns.length !== required.size) continue;
    choices.push({label:table.schema+'.'+table.name,description:table.isView ? 'View' : 'Table',
      detail:columns.length+(columns.length === 1 ? ' field' : ' fields')+
        (!required && table.skipped ? ' · '+table.skipped+' unsupported' : ''), table:{...table,columns}});
  }
  if (!choices.length) throw new Error('No table or view matches all fields in the report.');
  const picked = await vscode.window.showQuickPick(choices, {
    title:'SQL Server · Choose a table or view', ignoreFocusOut:true,
    placeHolder:required ? 'Only sources matching the report fields are shown.' : 'Search by schema or name'
  },token);
  if (!picked || token?.isCancellationRequested) return;
  const table = picked.table;
  const columns = table.columns.map(column => ({
    label:column.name, description:column.sqlType+' → '+column.type, column
  }));
  if (required) {
    const key = await vscode.window.showQuickPick(columns,{
      title:'Refresh '+picked.label+' · Order rows by', ignoreFocusOut:true,
      placeHolder:'Ascending order. Choose a unique field for running totals. Up to 10,000 rows.'
    }, token);
    if (key && !token?.isCancellationRequested) return {connection,table,orderBy:key.column.name};
    return;
  }

  for (const item of columns) item.picked = columns.length <= 256;
  let fields;
  do {
    const title = fields ? 'Choose 1 to 256 fields' : 'SQL Server · Choose fields from '+picked.label;
    if (fields) {
      const keep = new Set(fields);
      for (const item of columns) item.picked = keep.has(item);
    }
    fields = await vscode.window.showQuickPick(columns,{
      title, canPickMany:true, ignoreFocusOut:true, placeHolder:'The report saves field definitions only. Place fields on the design, then refresh in Print preview.'
    });
    if (!fields) return;
  } while (fields.length < 1 || fields.length > 256);
  return {connection,table:{...table,columns:fields.map(f => f.column)},orderBy:null};
}

// Ask for the server and database, then read the catalog with the current account. Nothing is saved.
async function connectSqlServer(token) {
  if (!vscode.workspace.isTrusted) throw new Error('Trust this workspace before connecting to SQL Server.');
  if (vscode.env.remoteName) throw new Error('Open the report in a local window to connect with your current account.');
  const server = await vscode.window.showInputBox({
    title:'SQL Server · Server', ignoreFocusOut:true, placeHolder:'Server, server\\instance or server,port',
    prompt:'Use your current account. Enter a server you trust. RptStudio does not save the connection.',
    validateInput:value => !value.trim() || /[;={}\r\n]/.test(value) ? 'Enter only a server name or address.' : undefined
  },token);
  if (!server || token?.isCancellationRequested) return;
  const database = await vscode.window.showInputBox({
    title:'SQL Server · Database', ignoreFocusOut:true, placeHolder:'Database name',
    prompt:'Press Enter to list tables and views on '+server.trim()+' using your current account.',
    validateInput:value => !value.trim() || /[;={}\r\n]/.test(value) ? 'Enter only a database name.' : undefined
  },token);
  if (!database || token?.isCancellationRequested) return;
  const connection = {server:server.trim(),database:database.trim()};
  const list = cancellation => run('sqlserver-schema',Buffer.alloc(0),connection,cancellation);
  let catalog;
  if (token) catalog = await list(token);
  else catalog = await vscode.window.withProgress({
    location:vscode.ProgressLocation.Notification, title:'Reading SQL Server tables and views…', cancellable:true
  }, async (_, cancellation) => {
    try { return await list(cancellation); }
    catch (error) { if (!cancellation.isCancellationRequested) throw error; }
  });
  if (!catalog || token?.isCancellationRequested) return;
  return {connection, catalog};
}

async function newReportFromSqlServer() {
  try {
    const selection = await chooseSqlServer();
    if (!selection) return;
    const folder = vscode.workspace.workspaceFolders?.find(f => f.uri.scheme === 'file');
    const target = await vscode.window.showSaveDialog({
      title:'Create report from SQL Server',filters:{'Crystal report':['rpt']},
      defaultUri:folder && vscode.Uri.joinPath(folder.uri,'Report.rpt')
    });
    if (!target) return;
    if (target.scheme !== 'file') throw new Error('Choose a local report file.');
    await run('new-sqlserver-report',Buffer.alloc(0),{target:target.fsPath,selection});
    await vscode.commands.executeCommand('vscode.openWith',target,'rptstudio.design');
  } catch (error) { void vscode.window.showErrorMessage(error.message); }
}

module.exports = {chooseSqlServer,connectSqlServer,newReportFromSqlServer};
