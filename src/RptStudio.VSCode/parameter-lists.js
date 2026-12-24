'use strict';
const vscode = require('vscode');
const path = require('node:path');
const {run} = require('./engine');
const {connectSqlServer} = require('./sql-server');

const MAX_FILE = 1024 * 1024;

// Fetch and Import for the List of Values in Create New Parameter and Edit Parameter. Native pickers choose the
// source; the engine reads it and merges the rows with the dialog's. It resolves with {values, message}, or with
// nothing when the user cancels. The connection and the file stay in this request: the report never stores them.
async function fillParameterList(kind, request) {
  if (!request || typeof request.type !== 'string' || !Array.isArray(request.current)) throw new Error('Reopen the parameter dialog.');
  const choose = {csv:chooseFile, sqlite:chooseSqlite, sqlserver:chooseServer}[kind];
  if (!choose) throw new Error('Choose Fetch or Import.');
  const source = await choose();
  if (!source) return;
  const current = request.current.map(row => ({value:String(row?.value ?? ''), description:row?.description == null ? null : String(row.description)}));
  const text = value => typeof value === 'string' ? value : null;
  const whole = value => Number.isInteger(value) ? value : null;
  const body = {type:request.type, current, replace:request.replace === true, defaultValue:text(request.defaultValue),
    minValue:text(request.minValue), maxValue:text(request.maxValue), minLength:whole(request.minLength), maxLength:whole(request.maxLength), source};
  return vscode.window.withProgress({
    location:vscode.ProgressLocation.Notification, cancellable:true,
    title:kind === 'csv' ? 'Reading the list of values…' : 'Fetching the list of values…'
  }, async (_, cancellation) => {
    try { return await run('parameter-list', Buffer.alloc(0), body, cancellation); }
    catch (error) { if (!cancellation.isCancellationRequested) throw error; }
  });
}

async function chooseFile() {
  const [file] = await vscode.window.showOpenDialog({
    title:'Import a list of values', canSelectMany:false, filters:{'CSV files':['csv'], 'Text files':['txt']}
  }) ?? [];
  if (!file) return;
  if ((await vscode.workspace.fs.stat(file)).size > MAX_FILE) throw new Error('Choose a file of 1 MiB or less. The list is unchanged.');
  let csv;
  try { csv = new TextDecoder('utf-8', {fatal:true}).decode(await vscode.workspace.fs.readFile(file)); }
  catch { throw new Error('Save the file as UTF-8 text. The list is unchanged.'); }
  return {csv, fileName:path.posix.basename(file.path)};
}

async function chooseSqlite() {
  const [database] = await vscode.window.showOpenDialog({
    title:'Fetch values from SQLite', canSelectMany:false, filters:{'SQLite databases':['sqlite','sqlite3','db']}
  }) ?? [];
  if (!database) return;
  if (database.scheme !== 'file') throw new Error('Choose a local SQLite database.');
  const schema = await run('sqlite-schema', Buffer.alloc(0), database.fsPath);
  const picked = await chooseColumns(schema.tables.map(table => ({label:table.name, table})), 'SQLite');
  if (!picked) return;
  return {sqlite:database.fsPath, table:picked.table.name, valueColumn:picked.value.name, labelColumn:picked.label?.name ?? null};
}

async function chooseServer() {
  const connected = await connectSqlServer();
  if (!connected) return;
  const picked = await chooseColumns(connected.catalog.map(table => ({
    label:table.schema+'.'+table.name, description:table.isView ? 'View' : 'Table', table
  })), 'SQL Server');
  if (!picked) return;
  return {sqlServer:connected.connection, object:picked.table, valueColumn:picked.value.name, labelColumn:picked.label?.name ?? null};
}

// The table, the column of values (the keys the report compares) and an optional column of labels.
// ignoreFocusOut: see sql-server.js.
async function chooseColumns(tables, source) {
  const table = await vscode.window.showQuickPick(tables, {
    title:source+' · Choose a table', ignoreFocusOut:true, placeHolder:'Each distinct value becomes one row of the list.'
  });
  if (!table) return;
  const columns = table.table.columns.map(column => ({
    label:column.name, description:column.sqlType ? column.sqlType+' → '+column.type : column.type, column
  }));
  const value = await vscode.window.showQuickPick(columns, {
    title:source+' · '+table.label+' · Values', ignoreFocusOut:true, placeHolder:'Choose the column of values: the keys that the report compares.'
  });
  if (!value) return;
  const label = await vscode.window.showQuickPick([{label:'No labels', description:'Show the values only', column:null}, ...columns], {
    title:source+' · '+table.label+' · Labels', ignoreFocusOut:true, placeHolder:'Choose the labels shown beside each value. The report saves values and labels, not the connection.'
  });
  if (!label) return;
  return {table:table.table, value:value.column, label:label.column};
}

module.exports = {fillParameterList};
