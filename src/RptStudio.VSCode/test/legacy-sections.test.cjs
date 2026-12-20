const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const {Report} = require('../document');
const {run} = require('../engine');
const {upgradeCopy} = require('../upgrade-copy');

const fixtures = path.resolve(__dirname, '../../../tests/fixtures');

test('legacy 8.5 archive inspection exposes ordered read-only section inventory', async t => {
  const folder = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-legacy-sections-'));
  t.after(() => fs.rm(folder, {recursive: true, force: true}));

  const groupedPath = path.join(fixtures, 'Legacy85Layout.rpt');
  const groupedBytes = await fs.readFile(groupedPath);
  const doc = await Report.open({fsPath: groupedPath});
  const summary = doc.layout.legacyArchive.layout;

  assert.equal(summary.problem ?? null, null);
  assert.equal(summary.areas, 7);
  assert.equal(summary.sections, 7);
  assert.equal(summary.objects, 8);
  assert.deepEqual(summary.sectionList, [
    {id: 'PH', label: 'Page header', objects: 2, heightTwips: 300},
    {id: 'PF', label: 'Page footer', objects: 0, heightTwips: 300},
    {id: 'RH', label: 'Report header', objects: 1, heightTwips: 420},
    {id: 'RF', label: 'Report footer', objects: 1, heightTwips: 300},
    {id: 'GH1', label: 'Group header 1', objects: 1, heightTwips: 300},
    {id: 'GF1', label: 'Group footer 1', objects: 1, heightTwips: 300},
    {id: 'D', label: 'Details', objects: 2, heightTwips: 300}
  ]);

  // Refuses edits and preserves bytes on Save As.
  await assert.rejects(() => run('save-design', groupedBytes, {labels: {':0': 'Edit'}}));
  const copyPath = path.join(folder, 'GroupedCopy.rpt');
  await doc.save({fsPath: copyPath}, false);
  assert.deepEqual(await fs.readFile(copyPath), groupedBytes);
});

test('partial and unsupported legacy archives omit sectionList and keep fallback behavior', async () => {
  for (const name of ['LegacyFields.rpt', 'LegacyArchive.rpt']) {
    const filePath = path.join(fixtures, name);
    const doc = await Report.open({fsPath: filePath});
    const summary = doc.layout.legacyArchive.layout;
    assert.match(summary.problem, /cannot count/);
    assert.equal(summary.sectionList, undefined);
    await assert.rejects(run('review-upgrade', Buffer.alloc(0), filePath), /8\.5/);
  }
});

test('upgrade shows omissions, honors cancellation and opens only a newly created copy', async () => {
  const file = fsPath => ({scheme:'file', fsPath});
  const source = file(path.join(os.tmpdir(), 'Orders.rpt'));
  const target = file(path.join(os.tmpdir(), 'New orders.rpt'));
  const detail = 'The editable Schema-7 copy omits a chart.';
  for (const stop of ['open','review','destination','failed','created']) {
    const events = [];
    const vscode = {
      Uri:{file},
      window:{
        async showOpenDialog() { return stop === 'open' ? undefined : [source]; },
        async showWarningMessage(message, options, action) {
          events.push('review');
          assert.match(message, /Orders\.rpt/);
          assert.equal(options.modal, true);
          assert.equal(options.detail, detail);
          assert.match(action, /Accept Losses/);
          if (stop !== 'review') return action;
        },
        async showSaveDialog(options) {
          events.push('destination');
          assert.equal(path.basename(options.defaultUri.fsPath), 'Orders-upgraded.rpt');
          if (stop !== 'destination') return target;
        }
      },
      commands:{async executeCommand(...args) {
        assert.deepEqual(args, ['vscode.openWith', target, 'rptstudio.design']);
        events.push('opened');
      }}
    };
    async function worker(command, bytes, request) {
      assert.equal(bytes.length, 0);
      events.push(command);
      if (command === 'review-upgrade') {
        assert.equal(request, source.fsPath);
        return {revision:'original', detail, hasLosses:true};
      }
      assert.equal(command, 'upgrade-copy');
      assert.deepEqual(request, {source:source.fsPath, target:target.fsPath, revision:'original', acceptLosses:true});
      if (stop === 'failed') throw new Error('Original changed');
      return true;
    }
    const operation = upgradeCopy(vscode, worker, 'rptstudio.design');
    if (stop === 'failed') await assert.rejects(operation, /Original changed/);
    else await operation;
    const count = {open:0, review:2, destination:3, failed:4, created:5}[stop];
    assert.deepEqual(events, ['review-upgrade','review','destination','upgrade-copy','opened'].slice(0, count));
  }
});
