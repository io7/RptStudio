// Fetch only successful main builds. Keep their original records beside the packages.
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const {execFileSync} = require('node:child_process');
const {readSource, checkPackage} = require('./check-package.cjs');

const editors = [
  {workflow: 'visual-studio.yml', editor: 'Visual Studio', artifact: 'RptStudio-VisualStudio-x64', file: 'RptStudio.vsix'},
  {workflow: 'vscode.yml', editor: 'VS Code', artifact: 'RptStudio-VSCode', file: 'rptstudio-vscode.vsix'}
];

function checkRun(run, commit, editor) {
  assert.equal(run?.headSha, commit, 'Missing successful ' + editor + ' main build for ' + commit);
  assert.equal(run.event, 'push');
  assert.equal(run.headBranch, 'main');
  assert.equal(run.conclusion, 'success');
  assert.equal(run.workflowName, editor + ' editor');
  assert.ok(Number.isSafeInteger(run.databaseId) && run.databaseId > 0);
  assert.equal(run.url, 'https://github.com/io7/RptStudio/actions/runs/' + run.databaseId);
}

function checkRecord(record, checked, run) {
  assert.deepEqual(checked.problems, []);
  const {build, ...original} = record;
  const {build: ignored, ...observed} = checked.record;
  assert.deepEqual(original, observed, 'Package differs from its original build record');
  assert.equal(build.url, run.url);
  assert.equal(build.workflow, run.workflowName);
  assert.equal(build.run, run.number);
  assert.ok(Number.isSafeInteger(build.attempt) && build.attempt > 0 && build.attempt <= run.attempt);
  assert.equal(build.pullRequest, null);
}

function checkVersions(previous, current) {
  for (const version of [previous, current]) assert.match(version, /^\d+\.\d+\.\d+$/);
  const before = previous.split('.').map(Number), after = current.split('.').map(Number);
  const i = before.findIndex((v, n) => v !== after[n]);
  assert.ok(i >= 0 && before[i] < after[i], 'Choose a rollback build with a lower version.');
}

function fetchPair(source, folder) {
  fs.mkdirSync(folder, {recursive: false});
  const repo = ['--repo', 'io7/RptStudio'];
  for (const {workflow, editor, artifact, file} of editors) {
    const [run] = JSON.parse(execFileSync('gh', ['run', 'list', ...repo, '--workflow', workflow,
      '--branch', 'main', '--event', 'push', '--commit', source.commit, '--status', 'success', '--limit', '1',
      '--json', 'headSha,event,headBranch,conclusion,workflowName,databaseId,url,number,attempt'], {encoding:'utf8'}));
    checkRun(run, source.commit, editor);
    const dir = path.join(folder, artifact);
    execFileSync('gh', ['run', 'download', String(run.databaseId), ...repo, '--name', artifact, '--dir', dir], {stdio:'inherit'});
    const pkg = path.join(dir, file);
    const record = JSON.parse(fs.readFileSync(pkg + '.record.json', 'utf8'));
    assert.equal(record.editor, editor);
    checkRecord(record, checkPackage(file, fs.readFileSync(pkg), source), run);
    for (const name of [file, file + '.record.json']) fs.renameSync(path.join(dir, name), path.join(folder, name));
    const line = [editor, record.version, source.commit, run.url, record.sha256].join(' | ');
    console.log(line);
    if (process.env.GITHUB_STEP_SUMMARY) fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, line + '\n\n');
  }
}

function main() {
  const {GITHUB_SHA, GITHUB_REF, ROLLBACK_SHA} = process.env;
  const current = readSource(process.cwd());
  assert.equal(GITHUB_REF, 'refs/heads/main');
  assert.equal(current.commit, GITHUB_SHA);
  assert.match(ROLLBACK_SHA, /^[a-f0-9]{40}$/);
  const history = execFileSync('git', ['rev-list', '--first-parent', 'HEAD'], {encoding:'utf8'});
  assert.ok(history.trim().split(/\r?\n/).slice(1).includes(ROLLBACK_SHA), 'Rollback must be an earlier main commit.');
  const root = path.resolve('artifacts/release');
  fs.mkdirSync(root, {recursive:true});
  const old = path.join(root, 'source');
  execFileSync('git', ['worktree', 'add', '--detach', old, ROLLBACK_SHA], {stdio:'inherit'});
  const previous = readSource(old);
  assert.equal(previous.commit, ROLLBACK_SHA);
  checkVersions(previous.version, current.version);
  fetchPair(previous, path.join(root, 'previous'));
  fetchPair(current, path.join(root, 'current'));
}

module.exports = {checkRun, checkRecord, checkVersions, fetchPair};
if (require.main === module) main();
