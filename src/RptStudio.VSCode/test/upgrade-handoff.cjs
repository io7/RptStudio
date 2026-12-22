'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {withWorkbench} = require('./desktop.cjs');

// The pinned public reports are downloaded by tools/get-legacy85-fixtures.cjs.
// Only the copies edited here go on to the Visual Studio half of the check.
async function handoff(directory) {
  const reports = [];
  for (const id of ['GR01', 'GR02', 'GR03', 'NF04']) {
    const source = path.resolve(__dirname, '../../../artifacts/test-inputs/legacy85', id + '.rpt');
    const original = await fs.readFile(source);
    const target = path.join(directory, id + '.rpt');
    const review = await run('review-upgrade', Buffer.alloc(0), source);
    await run('upgrade-copy', Buffer.alloc(0), {source, target, revision: review.revision, acceptLosses: review.hasLosses});
    const kind = id === 'NF04' ? 'Cross-tab' : 'Chart';
    async function read(file) {
      const layout = await run('inspect', await fs.readFile(file));
      const matches = layout.sections.flatMap(s => s.objects).filter(o => o.kind === kind);
      assert.equal(matches.length, 1, id + ' expected one ' + kind);
      return matches[0];
    }
    reports.push({id, source, original, target, read, object: await read(target)});
  }

  const files = reports.map(r => r.target);
  await withWorkbench(files[0], async ({report, editor, openFile, saveFile, closeFile}) => {
    for (const {id, source, original, target, object, read} of reports) {
      const file = path.join(path.dirname(report), path.basename(target));
      async function select(view) {
        const entry = view.locator('#tree').getByTitle(object.kind + ' · ' + object.name, {exact: true});
        if (await entry.isVisible()) await entry.click();
        else await view.locator('#object-picker').selectOption({label: await entry.getAttribute('aria-label')});
        return view.getByLabel(object.chart ? 'Chart title' : 'Grid lines', {exact: true});
      }
      const field = await select(file === report ? await editor(path.basename(file)) : await openFile(file));
      const expected = object.chart ? 'Edited in VS Code ' + id : !object.crossTab.options.showGrid;
      if (object.chart) await field.fill(expected);
      else await field.setChecked(expected);
      await saveFile(file);
      await closeFile(file);
      const reopened = await select(await openFile(file));
      assert.equal(object.chart ? await reopened.inputValue() : await reopened.isChecked(), expected);
      await closeFile(file);
      const saved = await read(file);
      assert.deepEqual(saved.bounds, object.bounds);
      if (object.chart) assert.deepEqual(saved.chart, {...object.chart, title: expected});
      else assert.deepEqual(saved.crossTab, {...object.crossTab, options: {...object.crossTab.options, showGrid: expected}});
      assert.deepEqual(await fs.readFile(source), original);
      await fs.copyFile(file, target);
      console.log('VS Code edited and reopened the upgraded ' + id + ' ' + object.kind + '.');
    }
  }, files.slice(1));
}

handoff(path.resolve(process.argv[2])).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
