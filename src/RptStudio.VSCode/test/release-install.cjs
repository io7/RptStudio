// Keep the same installation through failure, upgrade and rollback. The UI checks use
// fresh settings, but must open this installation without quietly repairing it first.
'use strict';
const assert = require('node:assert/strict');
const {createHash} = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const {runVSCodeCommand} = require('@vscode/test-electron');
const {version} = require('./desktop.cjs');

async function install(stage, release) {
  const extensions = path.join(release, 'extensions');
  assert.equal(process.env.RPTSTUDIO_TEST_EXTENSIONS, extensions);
  const cli = (...args) => runVSCodeCommand(['--user-data-dir=' + path.join(release, 'profile'), '--extensions-dir=' + extensions, ...args],
    {version, reuseMachineInstall:true, spawn:{timeout:90000}});
  const pkg = name => path.join(release, name, 'rptstudio-vscode.vsix');
  const installFile = file => cli('--install-extension', file, '--force');
  const expected = stage === 'upgrade' ? 'current' : 'previous';
  const record = JSON.parse(fs.readFileSync(pkg(expected) + '.record.json'));
  if (stage === 'failed-update') {
    assert.ok(!fs.existsSync(extensions), 'Expected an empty installation');
    await installFile(pkg('previous'));
    await verify();
    const damaged = path.join(release, 'incomplete.vsix');
    fs.writeFileSync(damaged, fs.readFileSync(pkg('current')).subarray(0, 1024));
    await assert.rejects(installFile(damaged), e => Number.isInteger(e.exitCode) && e.exitCode !== 0 && /zip|corrupt|central directory|incomplete/i.test(e.stderr + e.stdout));
  } else {
    assert.ok(stage === 'upgrade' || stage === 'rollback');
    await installFile(pkg(expected));
  }
  await verify();
  console.log('VS Code ' + stage + ' verified ' + record.version + ' from ' + record.commit);
  async function verify() {
    const {stdout} = await cli('--list-extensions', '--show-versions');
    assert.deepEqual(stdout.trim().split(/\r?\n/).filter(s => /^io7\.rptstudio@/i.test(s)), ['io7.rptstudio@' + record.version]);
    const installed = path.join(extensions, 'io7.rptstudio-' + record.version, 'engine');
    for (const [file, hash] of Object.entries(record.engine.assemblies))
      assert.equal(createHash('sha256').update(fs.readFileSync(path.join(installed, file))).digest('hex'), hash, file);
  }
}
if (require.main === module) install(process.argv[2], path.resolve(__dirname, '../../../artifacts/release')).catch(e => {console.error(e);process.exitCode = 1;});
