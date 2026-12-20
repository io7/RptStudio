'use strict';
const path = require('node:path');

async function upgradeCopy(vscode, run, viewType) {
  const filters = {'Crystal report':['rpt']};
  const [source] = await vscode.window.showOpenDialog({
    title:'Choose a Crystal Reports 8.5 report', canSelectMany:false, filters
  }) ?? [];
  if (!source) return;
  if (source.scheme !== 'file') throw new Error('Choose a local Crystal Reports 8.5 report.');

  const review = await run('review-upgrade', Buffer.alloc(0), source.fsPath);
  if (!review?.revision || !review.detail || typeof review.hasLosses !== 'boolean')
    throw new Error('The report engine did not provide a complete conversion review.');
  const action = review.hasLosses ? 'Accept Losses and Choose File…' : 'Choose New File…';
  const answer = await vscode.window.showWarningMessage(
    'Create an editable copy of ' + path.basename(source.fsPath) + '?',
    {modal:true, detail:review.detail}, action);
  if (answer !== action) return;

  const {dir, name} = path.parse(source.fsPath);
  const target = await vscode.window.showSaveDialog({
    title:'Create an editable copy', filters,
    defaultUri:vscode.Uri.file(path.join(dir, name + '-upgraded.rpt'))
  });
  if (!target) return;
  if (target.scheme !== 'file') throw new Error('Choose a local file on the extension host.');
  await run('upgrade-copy', Buffer.alloc(0), {
    source:source.fsPath, target:target.fsPath, revision:review.revision, acceptLosses:review.hasLosses
  });
  await vscode.commands.executeCommand('vscode.openWith', target, viewType);
}

module.exports = {upgradeCopy};
